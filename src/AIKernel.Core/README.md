# AIKernel.Core

AIKernel.Core 0.3.0 provides the .NET 10 runtime for capability registration, routing, and replay. NuGet restores AIKernel.Common and the Enums, Dtos, and Abstractions packages from the 0.3.0 line.

```sh
dotnet add package AIKernel.Core --version 0.3.0
```

Core は実行とルーティングを担当します。共有契約の型定義には AIKernel.NET のパッケージ、共通ユーティリティには AIKernel.Common を使います。独立した推論モデルや Provider を組み合わせる場合は、それぞれが要求する Core の版を確認してください。
