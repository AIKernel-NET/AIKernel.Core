using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;

namespace AIKernel.Kernel.Inference;

/// <summary>A dense transformer using immutable mapped Q1_0 weights and private request state.</summary>
public class DenseModelSession : IModelSession
{
    internal string? RegisteredModelId;
    internal readonly IDenseModelWeights file;
    internal Action<float[]>? LogitsObserver;
    internal readonly IMatrixOffload? gpu;
    private readonly bool quantizeGpuActivations;
    private readonly bool preserveQ8Arithmetic;
    private readonly bool profileEnabled=Environment.GetEnvironmentVariable("AIKERNEL_INFERENCE_PROFILE")=="1";
    private readonly IDenseChatTokenizer tokenizer;
    private readonly ModelTensor embedding, output;
    private readonly DenseLayer[] layers;
    private readonly TextGraph graph;
    private readonly float[] finalNorm;
    private readonly int width,hidden,heads,kvHeads,headSize,querySize,kvSize,context,threads;
    private readonly float epsilon;
    private readonly float[] frequencies;
    private readonly float ropeAmplitude;
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly string backend;
    private readonly string requestedInstructionSet;
    private string prefillBackend,decodeBackend;
    private int prefillThreads,decodeThreads;
    private CpuKernelTuner? tuner;
    private CpuAutoTuningOptions? tuningOptions;
    private CpuTuningStatus? tuningStatus;
    private Qwen3PrefixCache prefixCache=new(1,long.MaxValue);
    private Qwen3Workspace? workspace;
    private bool cleanupFailed;
    private bool integerWarmupComplete;
    /// <summary>Loads only supported bounded dense models. No CUDA library is loaded.</summary>
    internal DenseModelSession(string modelPath,int cpuThreads=4,int contextTokens=1024)
        : this(modelPath,cpuThreads,contextTokens,null,0) { }

    /// <summary>Selects a CPU instruction set per model. Null inherits AIKERNEL_CPU_GEMV; absent configuration uses auto.
    /// Explicit auto overrides the environment. Unsupported forced sets fail before the model is opened.</summary>
    internal DenseModelSession(string modelPath,int cpuThreads,int contextTokens,string? instructionSet)
        :this(modelPath,cpuThreads,contextTokens,null,0,instructionSet:instructionSet) { }

    /// <summary>Runs F32 and Q1_0 models with bounded, SSD-backed encoded weight pages.</summary>
    internal DenseModelSession(string modelPath, int cpuThreads, int contextTokens, string? instructionSet, GgufMemoryOptions memory)
        : this(modelPath, cpuThreads, contextTokens, null, 0, instructionSet: instructionSet,
            memory: memory ?? throw new ArgumentNullException(nameof(memory))) { }

    internal DenseModelSession(string modelPath,int cpuThreads,int contextTokens,int? deviceOrdinal,long maximumWeightBytes,
        bool vulkan=false,bool gpuQ8=false,string? instructionSet=null,CudaQ8Kernel? gpuInt8=null,GgufMemoryOptions? memory=null)
        : this(new DenseCheckpoint(modelPath), cpuThreads, contextTokens, deviceOrdinal, maximumWeightBytes,
            vulkan, gpuQ8, instructionSet, gpuInt8, memory) { }

    internal DenseModelSession(DenseCheckpoint checkpoint, int cpuThreads, int contextTokens, int? deviceOrdinal, long maximumWeightBytes,
        bool vulkan=false, bool gpuQ8=false, string? instructionSet=null, CudaQ8Kernel? gpuInt8=null, GgufMemoryOptions? memory=null)
    {
        if(cpuThreads<1||cpuThreads>6||contextTokens<64||contextTokens>2048)throw new ArgumentOutOfRangeException(nameof(cpuThreads));
        backend = ResolveHostKernel(instructionSet, out requestedInstructionSet);
        threads=cpuThreads;context=contextTokens;prefillBackend=decodeBackend=backend;prefillThreads=decodeThreads=cpuThreads;
        quantizeGpuActivations=gpuQ8;
        preserveQ8Arithmetic=deviceOrdinal.HasValue?gpuQ8||gpuInt8.HasValue:backend.EndsWith("-q8",StringComparison.Ordinal);
        if (memory is not null && (deviceOrdinal.HasValue || preserveQ8Arithmetic))
            throw new NotSupportedException("Paged Qwen3 weights currently require CPU kernels with FP32 activations.");
        file=checkpoint.Open(context,deviceOrdinal,maximumWeightBytes,vulkan,preserveQ8Arithmetic,gpuInt8,memory);
        var definition=file.Shape;
        width=definition.Width;hidden=definition.Hidden;heads=definition.Heads;kvHeads=definition.KvHeads;
        headSize=definition.HeadSize;epsilon=definition.Epsilon;
        querySize=heads*headSize;kvSize=kvHeads*headSize;
        embedding=file.Embedding;output=file.Output;finalNorm=file.FinalNorm;layers=file.Layers;
        graph = new(layers.Length);
        (frequencies,ropeAmplitude)=file.Rotary;
        tokenizer=file.Tokenizer;gpu=file.Device;
    }

    private static string ResolveHostKernel(string? requested, out string selected)
    {
        selected = QuantizedCpuMatrix.Requested(requested);
        return QuantizedCpuMatrix.Resolve(selected);
    }

    /// <summary>Total encoded weight bytes requested from the backing file by the AIKernel cache.</summary>
    public long? WeightBackingBytesRead => file.BackingBytesRead;

    /// <summary>The current capacity of the encoded weight cache.</summary>
    public long? WeightCacheCapacityBytes => file.CacheCapacityBytes;
    /// <summary>Selected and OS-supported instruction family.</summary>
    public string RequestedInstructionSet=>requestedInstructionSet;
    /// <inheritdoc />
    public string ExecutionBackend => gpu switch
    {
        PagedCudaMatrix { SingleOrdinal: not null } => "cuda-paged-single-gpu",
        PagedCudaMatrix => "cuda-paged-multi-gpu",
        VulkanQuantizedMatrix => "vulkan-matrix-offload",
        CudaQuantizedMatrix => "cuda-matrix-offload",
        _ => CpuBackend
    };
    /// <summary>Resident and peak weight page bytes by CUDA PCI device, excluding driver scratch.</summary>
    public IReadOnlyList<AIKernel.Kernel.Memory.VirtualMemoryDeviceUsage> GetDevicePageUsage() =>
        gpu is PagedCudaMatrix matrix ? matrix.Pool.GetUsage() : [];

    /// <summary>Actual matrix instruction set(s), including tuning decisions.</summary>
    public string CpuBackend=>prefillBackend==decodeBackend?prefillBackend:$"prefill={prefillBackend};decode={decodeBackend}";
    private string ActivationPrecision=>(gpu as CudaQuantizedMatrix)?.UsesInt8==true?"q8-int32":quantizeGpuActivations||backend.EndsWith("-q8",StringComparison.Ordinal)?"q8":"fp32";
    /// <summary>Most recent tuning decision, or null when tuning was not requested.</summary>
    public CpuTuningStatus? TuningStatus=>tuningStatus;
    /// <summary>Encoded mapped-file length, without FP32 expansion.</summary>
    public long WeightBytes=>file.Length;
    /// <summary>Trusted system-prefix payloads retained between requests. Read between requests.</summary>
    public Qwen3PrefixCacheStatistics PrefixCacheStatistics=>prefixCache.Statistics;
    // Constructor-time configuration for adapters that own several pinned canonical system prompts.
    internal void ConfigureTrustedPrefixCache(int maximumPrefixes,long maximumBytes)
    {
        if(workspace is not null)throw new InvalidOperationException("Configure trusted prefixes before inference or warmup.");
        var next=new Qwen3PrefixCache(maximumPrefixes,maximumBytes);prefixCache.Dispose();prefixCache=next;
    }

    /// <summary>Measures supported kernels on mapped weight samples. Call at startup or while admission is closed.</summary>
    public async Task<CpuTuningStatus> TuneCpuAsync(CpuAutoTuningOptions options,bool refresh=false,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (file.CacheCapacityBytes.HasValue) throw new NotSupportedException("CPU kernel tuning currently requires mapped weights.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string forced=requestedInstructionSet;
            if(!string.IsNullOrEmpty(forced)&&forced!="auto"&&forced!="q8-auto")
                return tuningStatus=new(backend,backend,"operator-forced","",0,0,threads,threads);
            if(Environment.GetEnvironmentVariable("AIKERNEL_Q1_KERNEL") is { } kernel&&kernel!="vector")
                return tuningStatus=new(backend,backend,"non-vector-kernel","",0,0,threads,threads);
            if(tuner is null||tuningOptions!=options)
            {
                var candidates=forced=="q8-auto"?Int8CpuMatrix.Candidates(includeAmx:false):new List<string>();
                if (forced != "q8-auto") CpuKernelTuner.AddFloatCandidates(candidates);
                if(candidates.Count==0)candidates.Add(backend);
                IEnumerable<int> counts=options.TuneThreadCount
                    ?new[]{1,2,4,6}.Where(n=>n<=Math.Min(threads,Environment.ProcessorCount)).Append(Math.Min(threads,Environment.ProcessorCount)).Distinct().OrderDescending()
                    :new[]{threads};
                var choices=candidates.SelectMany(b=>counts.Select(n=>new CpuKernelChoice(b,n)));
                tuner=new(options,CpuKernelTuner.Identity(options,threads,context,$"{file.Length}/{width}/{hidden}/{layers.Length}/{(forced=="q8-auto"?"q8-v1":"fp32")}/tuneThreads={options.TuneThreadCount}"),choices);
                tuningOptions=options;
            }
            var selected=await Task.Run(()=>tuner.Tune(ProbeKernel,ValidateKernel,refresh,cancellationToken),cancellationToken).ConfigureAwait(false);
            // The trusted prefix represents the same model/input across validated arithmetic kernels.
            prefillBackend=selected.PrefillBackend;decodeBackend=selected.DecodeBackend;prefillThreads=selected.PrefillThreads;decodeThreads=selected.DecodeThreads;tuningStatus=selected;
            return selected;
        }
        finally{gate.Release();}

        IEnumerable<ModelTensor> Samples(string phase)
        {
            foreach(int i in new[]{0,layers.Length/2,layers.Length-1}.Distinct())
            {yield return layers[i].Q;yield return layers[i].Gate;yield return layers[i].Down;}
            if(phase=="decode")yield return output with {Rows=Math.Min(8192,output.Rows)};
        }
        double ProbeKernel(string phase,CpuKernelChoice selected)
        {
            // Current prefill is repeated GEMV, not a batched GEMM or a VNNI kernel.
            var matrices=Samples(phase).ToArray();
            var inputs=matrices.Select(t=>Enumerable.Range(0,t.Columns).Select(i=>MathF.Sin(i*.017f)).ToArray()).ToArray();
            var outputs=matrices.Select(t=>new float[t.Rows]).ToArray();
            var parallel=new ParallelOptions{MaxDegreeOfParallelism=selected.Threads,CancellationToken=cancellationToken};
            var watch=Stopwatch.StartNew();
            for(int pass=0;pass<(phase=="prefill"?2:1);pass++)for(int i=0;i<matrices.Length;i++)
            {cancellationToken.ThrowIfCancellationRequested();file.Multiply(matrices[i],inputs[i],outputs[i],parallel,selected.Backend);}
            return Math.Max(watch.Elapsed.TotalMilliseconds,.000001);
        }
        bool ValidateKernel(CpuKernelChoice selected)
        {
            var parallel=new ParallelOptions{MaxDegreeOfParallelism=selected.Threads,CancellationToken=cancellationToken};
            foreach(var tensor in Samples("decode"))
            {
                cancellationToken.ThrowIfCancellationRequested();var sample=tensor with {Rows=Math.Min(8,tensor.Rows)};
                float[] x=Enumerable.Range(0,sample.Columns).Select(i=>MathF.Sin(i*.17f)).ToArray(),expected=new float[sample.Rows],actual=new float[sample.Rows];
                file.Multiply(sample,x,expected,parallel,
                    selected.Backend.EndsWith("-q8",StringComparison.Ordinal)?"scalar-q8":"scalar");
                file.Multiply(sample,x,actual,parallel,selected.Backend);
                for(int i=0;i<actual.Length;i++)if(!float.IsFinite(actual[i])||Math.Abs(actual[i]-expected[i])>.001f*Math.Max(1,Math.Abs(expected[i])))return false;
            }
            return true;
        }
    }

    /// <summary>Precomputes only a trusted system-prefix KV before accepting user requests.</summary>
    public async Task WarmupAsync(string system,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(system);
        if(system.Length>8192)throw new ArgumentException("System instructions exceed the input limit.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(()=>WithCleanup(()=>{
                if(prefixCache.Contains(system)&&(gpu is not CudaQuantizedMatrix {UsesInt8:true}||integerWarmupComplete))return 0;
                var prefix=tokenizer.Prefix(system);
                if(prefix.Count>=context)throw new ArgumentException("System prefix exceeds the context limit.");
                using var state=AcquireWorkspace(cancellationToken);state.Options.MaxDegreeOfParallelism=prefillThreads;
                for(int i=0;i<prefix.Count;i++){cancellationToken.ThrowIfCancellationRequested();Forward(prefix[i],i,state,prefillBackend);}
                // Calibrate output and single-label shapes before request admission too.
                if(gpu is CudaQuantizedMatrix cuda&&cuda.UsesInt8)
                {
                    Multiply(output,state.Normal,state.Logits,state.Options,prefillBackend);
                    Multiply(output with {Rows=1},state.Normal,state.Logits,state.Options,prefillBackend);
                    integerWarmupComplete=true;
                }
                prefixCache.Store(system,prefix.Count,state.Keys,state.Values,kvSize);
                return 0;
            }),cancellationToken).ConfigureAwait(false);
        }
        finally{gate.Release();}
    }
    /// <summary>Generates a bounded reply. Concurrent use is serialized; request KV state is never shared.</summary>
    public async Task<CpuGeneration> GenerateAsync(string system,string user,int maxNewTokens=128,CancellationToken cancellationToken=default)
    {
        if(maxNewTokens<1||maxNewTokens>256)throw new ArgumentOutOfRangeException(nameof(maxNewTokens));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try{return await Task.Run(()=>WithCleanup(()=>Run(system,user,maxNewTokens,null,cancellationToken)),cancellationToken).ConfigureAwait(false);}
        finally{gate.Release();}
    }
    /// <summary>Benchmark only: greedy generation for exactly tokenCount steps, including EOS tokens.
    /// This is not a user-facing reply API. Context limits and cancellation still apply.</summary>
    public async Task<CpuGeneration> GenerateBenchmarkAsync(string system,string user,int tokenCount=128,CancellationToken cancellationToken=default)
    {
        if(tokenCount<1||tokenCount>256)throw new ArgumentOutOfRangeException(nameof(tokenCount));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try{return await Task.Run(()=>WithCleanup(()=>Run(system,user,tokenCount,null,cancellationToken,ignoreEos:true)),cancellationToken).ConfigureAwait(false);}
        finally{gate.Release();}
    }
    /// <summary>Scores the next token over explicitly supplied single-token labels, without fabricated confidence.</summary>
    public async Task<CpuGeneration> ClassifyAsync(string system,string user,IReadOnlyList<string> labels,CancellationToken cancellationToken=default)
    {
        if(labels.Count is <2 or >16)throw new ArgumentException("Between two and sixteen labels required.");
        int[] ids=labels.Select(label=>{var encoded=tokenizer.Encode(label);return encoded.Count==1?encoded[0]:throw new ArgumentException("Labels must each encode to one token.");}).ToArray();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try{return await Task.Run(()=>WithCleanup(()=>Run(system,user,1,ids,cancellationToken)),cancellationToken).ConfigureAwait(false);}
        finally{gate.Release();}
    }
    private CpuGeneration Run(string system,string user,int maximum,int[]? choices,CancellationToken token,bool ignoreEos=false)
    {
        if(system.Length>8192||user.Length>4096)throw new ArgumentException("Text exceeds model input limit.");
        var profile=profileEnabled?new InferenceProfiler():null;
        if(profile is not null)(gpu as CudaQuantizedMatrix)?.BeginProfile();
        long stage=profile?.Start()??0;
        var prompt=tokenizer.Chat(system,user);
        profile?.Add(InferenceStage.Tokenization,stage);
        if(prompt.Count+maximum>context)throw new ArgumentException("Model context budget exceeded.");
        stage=profile?.Start()??0;
        var state=AcquireWorkspace(token);
        profile?.Add(InferenceStage.StateAllocation,stage);
        CpuGeneration result;
        try
        {
        state.Options.MaxDegreeOfParallelism=prefillThreads;var watch=Stopwatch.StartNew();var generated=new List<int>();
        stage=profile?.Start()??0;
        int prefixCount=tokenizer.Prefix(system).Count,begin=0;
        if(prefixCache.Get(system) is { } cached)
        {
            state.MarkUsed(cached.Count);
            for(int i=0;i<layers.Length;i++){cached.Keys[i].CopyTo(state.Keys[i],0);cached.Values[i].CopyTo(state.Values[i],0);}
            begin=cached.Count;
        }
        profile?.Add(InferenceStage.PrefixCopy,stage);
        if(profile is not null)profile.Phase=InferencePhase.Prefill;
        for(int i=begin;i<prompt.Count;i++)
        {
            token.ThrowIfCancellationRequested();Forward(prompt[i],i,state,prefillBackend,profile);
            if(i+1==prefixCount)
            {
                // Cache only trusted system instructions, never inquiry text or generated content.
                prefixCache.Store(system,prefixCount,state.Keys,state.Values,kvSize);
            }
        }
        long prefillTicks=watch.ElapsedTicks;int decodeForwards=0;state.Options.MaxDegreeOfParallelism=decodeThreads;
        if(profile is not null)profile.Phase=InferencePhase.Decode;
        var finish=ignoreEos?"benchmark-fixed-tokens":"length";
        for(int step=0;step<maximum;step++)
        {
            token.ThrowIfCancellationRequested();
            int next;
            if(choices is not null)
            {
                float best=float.NegativeInfinity;next=choices[0];var score=state.Logits;
                foreach(int id in choices)
                {
                    var row=output.Row(id);
                    Multiply(row,state.Normal,score,state.Options,decodeBackend,profile);
                    if(score[0]>best){best=score[0];next=id;}
                }
                if(!float.IsFinite(best))throw new ArithmeticException("Non-finite model score.");
            }
            else
            {
                Multiply(output,state.Normal,state.Logits,state.Options,decodeBackend,profile);
                next = SelectOutput(state.Logits, profile);
            }
            if(tokenizer.IsStopToken(next)&&!ignoreEos){finish="stop";break;}
            generated.Add(next);
            if(choices is not null){finish="classified";break;}
            if(step+1<maximum){Forward(next,prompt.Count+step,state,decodeBackend,profile);decodeForwards++;}
        }
        long elapsed=watch.ElapsedMilliseconds;
        double prefillMs=(double)prefillTicks*1000/Stopwatch.Frequency,decodeMs=watch.Elapsed.TotalMilliseconds-prefillMs;
        tuner?.Observe("prefill",prefillBackend+"@"+prefillThreads,prompt.Count,prompt.Count-begin,prefillMs);
        if(choices is null)tuner?.Observe("decode",decodeBackend+"@"+decodeThreads,prompt.Count+generated.Count,generated.Count,decodeMs);
        result=new(ignoreEos?string.Empty:tokenizer.DecodeReply(generated),prompt.Count,generated.Count,finish,elapsed,CpuBackend)
        {ActivationPrecision=ActivationPrecision,GeneratedTokenSha256=ignoreEos?GeneratedTokenDigest.Compute(generated):null,PrefillMilliseconds=prefillMs,DecodeMilliseconds=decodeMs,PrefillForwardTokens=prompt.Count-begin,DecodeForwardTokens=decodeForwards,PrefillThreads=prefillThreads,DecodeThreads=decodeThreads};
        }
        finally
        {
            if(profile is not null)profile.Phase=InferencePhase.Request;
            stage=profile?.Start()??0;state.Dispose();profile?.Add(InferenceStage.StateClear,stage);
        }
        if(profile is null)return result;
        var snapshot=profile.Snapshot(width,hidden,layers.Length,heads,kvHeads,headSize,context,CpuBackend,
            ActivationPrecision);
        return result with {Profile=snapshot with {CudaMatrix=(gpu as CudaQuantizedMatrix)?.ReadProfile()}};
    }
    internal long DeviceWeightBytes=>gpu?.WeightBytes??0;
    internal string? DevicePciBusId=>gpu?.PciBusId;
    private int SelectOutput(float[] logits, InferenceProfiler? profile)
    {
        LogitsObserver?.Invoke(logits);
        long start = profile?.Start() ?? 0;
        float best = float.NegativeInfinity;
        int selected = 0;
        for (int i = 0; i < logits.Length; i++)
            if (logits[i] > best) { best = logits[i]; selected = i; }
        profile?.Add(InferenceStage.Argmax, start);
        if (!float.IsFinite(best)) throw new ArithmeticException("Non-finite model logits.");
        return selected;
    }

    internal CudaQ8Statistics? CudaQ8Statistics=>(gpu as CudaQuantizedMatrix)?.Statistics;
    internal object? VulkanDiagnostics=>(gpu as VulkanQuantizedMatrix)?.Diagnostics;
    internal long VulkanRecoveredProjections=>(gpu as VulkanQuantizedMatrix)?.RecoveredProjections ?? 0;
    internal VulkanComputeDeviceInfo? VulkanDevice=>(gpu as VulkanQuantizedMatrix)?.DeviceInfo;
    private T WithCleanup<T>(Func<T> work)
    {
        if(cleanupFailed)throw new InvalidOperationException("Model disabled after GPU scratch clearing failure.");
        // Runs inside the admission gate. A cancelled queued request must not wipe another request's scratch.
        return WeightPaging.WithCleanup(this, work, () => cleanupFailed = true);
    }
    private void Multiply(ModelTensor tensor,float[] input,float[] output,ParallelOptions options,string selectedBackend,InferenceProfiler? profile=null,PreparedQ8Activation? prepared=null)
    {
        long started=profile?.Start()??0;
        if(gpu is null)file.Multiply(tensor,input,output,options,selectedBackend,profile,prepared);
        else if(quantizeGpuActivations&&tensor.UsesBinaryWeights)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            using var owned=prepared is null?new PreparedQ8Activation(input,tensor.Columns,true,profile):null;
            var activation=prepared??owned!;activation.Validate(input,tensor.Columns,rounded:true);
            file.MultiplyDevice(tensor,activation.Rounded!,output,options.CancellationToken,profile);
        }
        else file.MultiplyDevice(tensor,input,output,options.CancellationToken,profile,prepared);
        profile?.Add(InferenceStage.Matrix,started);
    }
    private PreparedQ8Activation? PrepareShared(float[] input,string selectedBackend,bool hasQ1,InferenceProfiler? profile)
    {
        bool quantized=gpu is null?Int8CpuMatrix.IsBackend(selectedBackend)||Int8CpuMatrix.IsRoundedFloatBackend(selectedBackend)
            :quantizeGpuActivations||(gpu as CudaQuantizedMatrix)?.UsesInt8==true;
        if(!hasQ1||!quantized)return null;
        bool rounded=gpu is null?Int8CpuMatrix.IsRoundedFloatBackend(selectedBackend):quantizeGpuActivations;
        return new(input,input.Length,rounded,profile,InferenceStage.SharedQuantization);
    }
    private void Forward(int id,int position,Qwen3Workspace s,string selectedBackend,InferenceProfiler? profile=null)
    {
        long stage=profile?.Start()??0;
        s.MarkUsed(position+1);
        file.ReadRow(embedding, id, s.X);
        profile?.Add(InferenceStage.Embedding,stage);
        stage=profile?.Start()??0;s.PrepareRope(position,frequencies,ropeAmplitude);profile?.Add(InferenceStage.Rope,stage);
        foreach (int index in graph.Layers(s.Options.CancellationToken))
        {
            var l=WeightPaging.Layer(file, index, s.Options.CancellationToken);
            stage=profile?.Start()??0;
            Norm(s.X,l.Norm,s.Normal,epsilon);
            profile?.Add(InferenceStage.Normalization,stage);
            using(var prepared=PrepareShared(s.Normal,selectedBackend,l.Q.UsesBinaryWeights||l.K.UsesBinaryWeights||l.V.UsesBinaryWeights,profile))
            {
                Multiply(l.Q,s.Normal,s.Q,s.Options,selectedBackend,profile,prepared);
                Multiply(l.K,s.Normal,s.K,s.Options,selectedBackend,profile,prepared);
                Multiply(l.V,s.Normal,s.V,s.Options,selectedBackend,profile,prepared);
            }
            stage=profile?.Start()??0;
            NormalizeHeads(s.Q, l.QNorm);
            NormalizeHeads(s.K, l.KNorm);
            profile?.Add(InferenceStage.Normalization,stage);
            stage=profile?.Start()??0;
            bool interleaved = file is GgufDenseWeights { Llama3: true };
            s.Rotate(s.Q,heads,headSize,interleaved);s.Rotate(s.K,kvHeads,headSize,interleaved);
            profile?.Add(InferenceStage.Rope,stage);
            stage=profile?.Start()??0;
            DenseAttentionKernel.Attend(s, index, position, preserveQ8Arithmetic);
            profile?.Add(InferenceStage.Attention,stage);
            Multiply(l.O,s.Attention,s.Projected,s.Options,selectedBackend,profile);
            stage=profile?.Start()??0;
            InferenceVectorMath.Add(s.X,s.Projected);
            profile?.Add(InferenceStage.Residual,stage);
            stage=profile?.Start()??0;
            Norm(s.X,l.FfnNorm,s.Normal,epsilon);
            profile?.Add(InferenceStage.Normalization,stage);
            using(var prepared=PrepareShared(s.Normal,selectedBackend,l.Gate.UsesBinaryWeights||l.Up.UsesBinaryWeights,profile))
            {
                Multiply(l.Gate,s.Normal,s.Gate,s.Options,selectedBackend,profile,prepared);
                Multiply(l.Up,s.Normal,s.Up,s.Options,selectedBackend,profile,prepared);
            }
            stage=profile?.Start()??0;
            InferenceVectorMath.SwiGlu(s.Gate, s.Up, hidden, preserveQ8Arithmetic);
            profile?.Add(InferenceStage.SwiGLU,stage);
            Multiply(l.Down,s.Gate,s.Projected,s.Options,selectedBackend,profile);
            stage=profile?.Start()??0;
            InferenceVectorMath.Add(s.X,s.Projected);
            profile?.Add(InferenceStage.Residual,stage);
        }
        stage=profile?.Start()??0;
        Norm(s.X,finalNorm,s.Normal,epsilon);
        profile?.Add(InferenceStage.Normalization,stage);
    }
    private void NormalizeHeads(float[] tensor, float[] weights)
    {
        if (weights.Length == 0) return;
        for (int offset = 0; offset < tensor.Length; offset += headSize)
        {
            var head = tensor.AsSpan(offset, headSize);
            Norm(head, weights, head, epsilon);
        }
    }
    private Qwen3Workspace AcquireWorkspace(CancellationToken token)
        => (workspace ??= new(width,hidden,querySize,kvSize,heads,headSize,file.VocabularySize,layers.Length,context))
            .Acquire(token, threads, requestedInstructionSet);
    private void Norm(ReadOnlySpan<float> x, ReadOnlySpan<float> weights, Span<float> output, float epsilon)
        => DenseAttentionKernel.Normalize(x, weights, output, epsilon, preserveQ8Arithmetic);
    /// <summary>Dispose only after active requests have stopped.</summary>
    public void Dispose(){workspace?.Dispose();workspace=null;prefixCache.Dispose();try{file.Dispose();}finally{gate.Dispose();}}
}
