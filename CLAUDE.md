## エラー処理は、まず AIKernel.Common.Results を検討する

エラー処理を追加するときは、`src/AIKernel.Common/Results/` から、呼び出し元に伝える情報に合う型を選ぶ。`Result<T>` の `Bind` と LINQ の法則は `tests/AIKernel.Core.Tests/Common/ResultMonadLawProperties.cs` で検査している。

### 型の選び方

- **Result\<T\>**： 検証の失敗を値で返し、最初の失敗で後続の検証を短絡する。`Select`／`SelectMany` があるので LINQ クエリ構文で書ける。
  - 注意： `Map`／`Bind` はデリゲートが投げた例外を捕捉し、`ErrorContext`（UNHANDLED_EXCEPTION＋メッセージ＋型名）に変換する。**元の例外オブジェクト・Data・InnerException は残らない**。例外の詳細が呼び出し元の契約に含まれる場合は、例外を保持する経路を選ぶ。
- **Either\<L, R\>**： 左に任意の型を保持できる。**元の例外をそのまま運びたいとき**はこちら（例： ライブラリ走査で候補ごとの成否と例外を一緒に返す）。`Either<Exception, T>` が典型形。
  - 注意： `MonadicDecision.RightWhen` に渡す左右の式は、C# の引数評価により両方とも呼び出し前に実行される。片側だけで取得・破棄したい場合は先に分岐する。
- **Option\<T\>**： 本当に任意な値だけに使う。**存在するのに壊れている値を None に落とさない**（受け入れ範囲が広がってしまう）。`MonadicDecision.OptionalText` は空白も欠落として扱うので、「null だけが未指定」という規約の場所では使わない。
- **`ResultStep<TState, TValue>`**： 状態とリプレイ記録を伴うパイプラインの一段を表す。

非同期処理で取消を呼び出し元へ伝える境界では、`Try.RunCancellableAsync(() => ReadAsync(token))` のようにトークンを処理に渡す。`OperationCanceledException` とその派生型は伝播し、その他の例外は失敗値になる。後続の `Task<Result<T>>` の `Bind` や `Try.RunAsync` で包むと、そこで取消が失敗値に変わりうる。取消を伝える契約は呼び出し元まで通して検証する。

### 例

```csharp
// Result：値の検証を LINQ で連鎖（失敗は最初の理由で短絡）
var validated =
    from id in CheckId(doc)              // Result<...>
    from sha in CheckWeightsSha(doc)     // Result<...>
    select (id, sha);

// Either：例外そのものを保持して呼び出し元へ
static Either<Exception, T> TryRead<T>(Func<T> read)
{
    try { return Either<Exception, T>.FromRight(read()); }
    catch (IOException ex) { return Either<Exception, T>.FromLeft(ex); }
}
```

### やらないこと

- 新しいモナド型・独自の Result 亜種を作らない。必要な意味論は既存の型のどれかにあるはずなので、まず探す。
- 観測できる振る舞い（例外の型、Data の理由コード、InnerException の連鎖）を、書き換えの都合で変えない。変える必要があるなら、まず報告する。

