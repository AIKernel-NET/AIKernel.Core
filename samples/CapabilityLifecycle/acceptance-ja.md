# Capability 0.4.0 契約固定と参照実装の確認記録

この記録は.NET 10で実施した当初の試験です。0.4.0候補の対象は、後続の決定により.NET 11となりました。

2026年12月5日。対象は .NET 10 の汎用 Capability 契約と Windows x64 の管理DLL参照実装。

## 固定した契約

正本は [AIKernel.NET の 69e5d0d](https://github.com/AIKernel-NET/AIKernel.NET/commit/69e5d0d20fb309cbc717d75fbf882dede309c318)。

| 契約 | 責務 |
| --- | --- |
| `ICapabilityLifecycle` | 登録、検証、有効化、無効化、登録解除、一覧。検証結果はマウント、登録、ROMと実装のダイジェスト、ポリシー版に結び付く。 |
| `ICapabilityModuleInvoker`（既存） | 有効なモジュールの宣言済み操作を呼び出し、呼び出しIDに対応する結果を返す。 |
| `ISceneControlCapability` | シーンの取得、版を指定した一括更新、モデルの追加、改名、削除、再読込。 |
| `ISceneActionCapability` | プリセット・演出定義の保存と一覧、版を指定した再生、停止、再生状態の取得、定義の削除。 |
| `IScenePerformanceCapability` | 一時制御の開始、値の適用、期限更新、解放。利用者、モデルの版、制御対象を照合する。 |

ホストは運用者が承認した読み取り専用マウントに対して登録を受け付ける。検証ではROMとDLLのSHA-256、記述子、エントリポイントのメタデータを確認する。有効化時にも同じバイト列を照合し、有効な間だけ呼び出しを受け付ける。無効化を開始すると新規呼び出しを閉じる。実行中の呼び出しがある場合は `InUse` を返し、完了後に再度無効化できる。

## Windows での観測

| 対象 | 結果 | 確認範囲 |
| --- | --- | --- |
| AIKernel.NET の共有契約 | 176/176 合格 | 正本を .NET SDK 10.0.404 の Release 構成で試験 |
| 参照実装のソース | 14/14 合格 | 実DLLの有効化・実行、権限と改変の拒否、無効化中の呼び出し、シーン操作・演出・一時制御、更新前キャンセル |
| 独立した利用側からの同じ試験 | 14/14 合格 | ホストをローカルnupkgの `PackageReference` で復元し、テスト用モジュールとシーンのサンプルをソース参照して実行 |

実行例では UTF-8 の `abc` から SHA-256 `ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad` を得た。各ルートの14件は同じケースを繰り返した数である。手順は [サンプルREADME](README.md) を参照。

## 利用開始の判定

契約を固定し、ローカルパッケージからの実行を確認した。確認時点では NuGet.org で `AIKernel.Contracts.PackageManagement`、`AIKernel.Contracts.CapabilityLifecycle`、`AIKernel.Contracts.SceneControl`、`AIKernel.Core.CapabilityLifecycle` の 0.4.0 を取得できない。公開版を前提とする移行の開始条件は保留。

シーンの参照実装はプロセス内で動作する。時間補間と待機を含む並列演出は `Unsupported` を返す。描画、永続化、移行先との実機結合、他OSは今回の試験範囲外。別途試行した既存の `AIKernel.Core.Tests` はテスト開始前にKernelでコンパイルが停止した。既定の公開依存では仮想メモリ型が不足し、開発ソースへ参照をそろえた診断でもVFSセッションの戻り型などに不一致が残る。既存Core全体の合格は未確認。

署名の採用方針、複数リポジトリの優先順位、`last` のプレリリース扱い、公開時期と形式は著者判断として保留する。
