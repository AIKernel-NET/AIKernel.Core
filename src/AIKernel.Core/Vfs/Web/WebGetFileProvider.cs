namespace AIKernel.Core.Vfs.Web;

using AIKernel.Common.Results;
using AIKernel.Core.Time;
using AIKernel.Core.Vfs.Abstractions;
using AIKernel.Dtos.Vfs;
using AIKernel.Vfs;
using Microsoft.Extensions.Options;
using System.Net;

/// <summary>[EN] Documents this public package API member. [JA] WebGetFileProvider を表します。</summary>
/// <include file="docs.en.xml" path="doc/members/member[@name='T:AIKernel.Core.Vfs.Web.WebGetFileProvider']/summary" />
/// <include file="docs.ja.xml" path="doc/members/member[@name='T:AIKernel.Core.Vfs.Web.WebGetFileProvider']/summary" />
public sealed class WebGetFileProvider : FileProviderBase
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly string? _probePath;

    /// <summary>[EN] Documents this public package API member. [JA] WebGetFileProvider を取得します。</summary>
    /// <include file="docs.en.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.#ctor']/summary" />
    /// <include file="docs.ja.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.#ctor']/summary" />
    public WebGetFileProvider(
        IOptions<WebGetFileProviderOptions> options,
        HttpClient httpClient,
        IKernelClock? clock = null)
        : this(
            options?.Value ?? throw new ArgumentNullException(nameof(options)),
            httpClient,
            clock)
    {
    }

    /// <summary>[EN] Documents this public package API member. [JA] WebGetFileProvider を取得します。</summary>
    /// <include file="docs.en.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.#ctor']/summary" />
    /// <include file="docs.ja.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.#ctor']/summary" />
    public WebGetFileProvider(
        WebGetFileProviderOptions options,
        HttpClient httpClient,
        IKernelClock? clock = null)
        : base(
            options.ProviderId,
            options.Name,
            clock ?? options.Clock,
            options.CredentialValidator)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);

        if (options.BaseUri is null)
        {
            throw new ArgumentException(
                "WebGetFileProvider BaseUri is required.",
                nameof(options));
        }

        if (options.BaseUri.Scheme is not "http" and not "https")
        {
            throw new ArgumentException(
                "WebGetFileProvider only supports http and https.",
                nameof(options));
        }

        _baseUri = new Uri(options.BaseUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
        _probePath = options.ProbePath;
        _httpClient = httpClient;
    }

    /// <summary>[EN] Documents this public package API member. [JA] IsAvailableAsync を実行します。</summary>
    /// <include file="docs.en.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.IsAvailableAsync']/summary" />
    /// <include file="docs.ja.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.IsAvailableAsync']/summary" />
    public override async Task<bool> IsAvailableAsync()
    {
        if (_probePath is null)
        {
            return true;
        }

        return (await Try.RunAsync(async () =>
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Head,
                ResolveUri(_probePath));

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode
                || response.StatusCode == HttpStatusCode.MethodNotAllowed;
        }).ConfigureAwait(false)).Match(
            _ => false,
            value => value);
    }

    /// <summary>[EN] Documents this public package API member. [JA] GetHealthAsync を実行します。</summary>
    /// <include file="docs.en.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.GetHealthAsync']/summary" />
    /// <include file="docs.ja.xml" path="doc/members/member[@name='M:AIKernel.Core.Vfs.Web.WebGetFileProvider.GetHealthAsync']/summary" />
    public override async Task<VfsProviderHealth> GetHealthAsync()
    {
        var available = await IsAvailableAsync()
            .ConfigureAwait(false);

        return new VfsProviderHealth
        {
            IsHealthy = available,
            Message = MonadicDecision.SelectText(
                available,
                "Web GET provider probe failed.",
                "OK"),
            CheckedAtUtc = Clock.Now
        };
    }

    /// <summary>EN: Executes the OpenSessionCoreAsync operation on the AIKernel public contract surface. JA: AIKernel の公開契約サーフェスで OpenSessionCoreAsync 操作を実行します。</summary>
    protected override Task<IVfsSessionHandle> OpenSessionCoreAsync(string sessionId)
    {
        IVfsSessionHandle session = new WebGetFileSession(
            sessionId,
            _baseUri,
            _httpClient,
            Clock);

        return Task.FromResult(session);
    }

    private Uri ResolveUri(string path)
    {
        var normalized = VfsPathRules.Normalize(path);

        var escaped = string.Join(
            '/',
            normalized
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));

        return new Uri(_baseUri, escaped);
    }
}
