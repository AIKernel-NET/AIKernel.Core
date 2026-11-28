# Bonsai CTG decision evidence

Run the sample against a feed containing the 0.3.0 candidate. It reads a GGUF, the three files under `rom/governance`, and a case containing `id`, `facts`, `proposal`, `hostRequirements`, and `expectedGate`. Supply a private output directory owned by the operator. It stores the literal observation and proposal, including any sensitive data in them.

```
dotnet run --project tools/CtgEvidence -- model.gguf rom/governance case.json private-output
python tools/CtgEvidence/verify.py private-output/<evidence-id> --producer windows
```

The command calls `EvaluateProposalTraceAsync` once and writes the returned trace alongside its originals. A completed denied decision also has an archive. A failed council does not have a complete archive.

The state and action originals are the UTF-8 JSON used by that evaluation. The ROM original contains the verified Logos, Ethos and Pathos source bytes in that order, following the ASCII header `AIKernel.CTG.CouncilROM.v1\n`. Each source starts with a four-byte little-endian length. The three identifiers, source paths and individual digests remain in the votes. `ReplayLogHash` in the trace is lowercase hexadecimal. The replay producer retains its existing `replay:sha256:` identity and platform newline rules. The verifier checks both identities and the per-step hash. The digest of the stored replay JSON file is a separate file checksum.
