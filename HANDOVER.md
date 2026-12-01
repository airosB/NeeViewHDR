# HANDOVER

## 関連ドキュメント
- 実装開始前の初期条件、ログ運用、再現手順、最初の着手順: [HANDOVER_BOOTSTRAP.md](HANDOVER_BOOTSTRAP.md)
- 2026-11-30時点の即時引き継ぎパック（再現状況、ログ読解、作業指示文）: [HDR_DEBUG_HANDOFF_2026-11-30.md](HDR_DEBUG_HANDOFF_2026-11-30.md)

## 2026-11-30 解決済み: アスペクト比崩れ（SDRフォールバック）

- **実際の症状**: HDR+SDR 混在の高速ナビゲーション中に、目的の HDR 画像に止まった瞬間、約1秒間だけ**アスペクト比が崩れた SDR 画像**が表示されてから正しい HDR 画像に切り替わる。
- **根本原因**: `Stretch.Fill` が2か所で残っていた。
  1. `BrushImageContentControl.CreateTarget` — Suppress 経路（HDR→PNG）で縦長 PNG をランドスケープコンテナに引き延ばす。
  2. `HdrSwapChainImageContentControl._fallbackRectangle` — コンストラクタ実行順序バグにより `initialPreferHdrPresentation` が常に false になり、HDR モードでも `Stretch.Fill` を使用していた。
- **状態**: 解決済み（後述「直近で実施済みの変更」参照）。

### 以前の再発報告（HDRGEN ready=0 問題、現時点では未再現）
- `HDRGEN: ready generation=0`、`committed generation=0`、`watchdog-timeout=2` という状態が一時期観測されていた。
- 解決後ログでは `HDR transition committed reason=ready=1`、`aspect-mismatch-warning=0` を確認。
- ReadyForDisplay 未発火が独立した問題として再発する可能性は排除できていないが、現時点では症状なし。

## 直近で実施済みの変更（2026-12-02）: HDR 子ウィンドウの作り直し（未実機確認）

### 問題
- ズーム時に直前のズーム・パン位置に黒い領域が残る（拡大率が大きいときのみ）。
- 極端なズームで `UCEERR_RENDERTHREADFAILURE`（`HwndTarget.UpdateWindowPos` から）で落ちる。
- HDR 画像の上でクリック・ホイールが効かない。
- ズームすると画像がタイトルバーの上まで広がる。

### 原因の見立て
子ウィンドウを `HwndSource`（WPF の描画先）として作り、ズーム後の画像の大きさまで `SetWindowPos` で広げていた。
- 子ウィンドウは WPF の切り抜きを受けないので、ビューの外にはみ出す。
- 子ウィンドウがマウスを受け取り、WPF 側に届かない。
- `HwndSource` は同じウィンドウに WPF 自身の描画面を持つため、巨大化すると描画スレッドが失敗する。黒い領域もこの描画面か、移動後に親側が描き直されないことによるものと推測（未確認）。

### 修正内容（`HdrSwapChainHost.cs` 中心）
1. 子ウィンドウを `CreateWindowEx` の素の Win32 ウィンドウに変更。`WS_DISABLED` と `WM_NCHITTEST` → `HTTRANSPARENT` でマウスを親に通す。ホストは `Focusable=false` / `IsHitTestVisible=false`。
2. 子ウィンドウの位置は `TryComputePresentationGeometry()` で計算する。画像の4隅を親クライアントのデバイスピクセルに変換し、祖先の切り抜き（`VisualTreeHelper.GetClip` / `ClipToBounds`）と親クライアント領域で切り抜いた、見えている部分だけにする。`OnWindowPositionChanged` では base を呼ばない。
3. 子ウィンドウが動いたら、元の位置を親ウィンドウに `InvalidateRect` して描き直してもらう。
4. ズーム・パン・回転はシェーダーで描く。子ウィンドウ内の位置から画像内の位置への対応（`MapOrigin` / `MapAxisY`）を CPU 側で求め、画像の外は黒にする。
5. スワップチェーンは `Scaling.None` にして、子ウィンドウより小さいときだけ `ResizeBuffers` で切り抜き範囲の大きさまで広げる。
6. 位置の追いかけは、祖先の `RenderTransform.Changed` と `NotifyRenderTransformChanged()` を受けて `CompositionTarget.Rendering` で行い、8 フレーム変化がなければ止める（アニメーション中のズーム・スクロールにも追従するため）。
7. 表示準備の判定（`FramePresented` の出力サイズ）には、従来どおりズームを含まないレイアウト上の大きさを渡す。

### 追加修正（同日）
- ピクセルシェーダーのソースに日本語のコメントを入れたところ、コンパイラに渡る長さがずれて `X3000: unexpected end of file` になり、シェーダーなしの経路（SDR 表示）に落ちていた。シェーダーのソースは ASCII だけにする。
- 画像5枚目以降の表示位置が原点で固定される不具合（HDR オフでも発生）を修正。
  - 原因: このフォークでは `PageFrameContainerFactory.Update` が別ページでも `PageFrameContent` を使い回す（upstream は `IsMatch` のときだけ再利用）。一方、`PageFrameTransformAccessor._source` は最初のページのキーに固定されたままだった。開始時の配置（`ScrollContentToOrigin`）は新しいページのキーに書き込むので表示に反映されず、`ResetPerSlotTransform` で (0,0) にされた古いキーの位置が使われていた。
  - 修正: `PageFrameTransformAccessor.SetSourceKey()` を追加し、`PageFrameContent.SetSource` で新しいページのキーに付け替える。付け替え中は `DetachTransform()` で購読を外す（`UpdateTransform()` でつなぎ直す）。
  - `Activity_IsSelectedChanged` の `ResetPerSlotTransform` はそのまま残している。キーの付け替えで不要になった可能性があるが未検証。
- 黒い領域とタイトルバーへのはみ出しが残っていた件を修正。
  - 原因: `HwndHost.WndProc` が `WM_WINDOWPOSCHANGING` で、子ウィンドウの位置と大きさを `CalculateAssignedRC()`（レイアウト矩形を RenderTransform 込みで変換した外接矩形、切り抜きなし）に強制的に書き換えていた。こちらの `SetWindowPos` は効いておらず、切り抜いた範囲を前提に左上合わせで描いた内容が、切り抜き前の大きさのウィンドウに表示されていた。その結果、絵がずれて残りが黒くなり、ズームの中心も見た目とずれていた。ログの `ApplyWindowRect` は要求した値で、実際の位置ではない点に注意。
  - 修正: `WndProc` を上書きし、`WM_WINDOWPOSCHANGING` では base を呼ばずに `_appliedWindowRect` を入れる（未決定なら 0x0）。`_appliedWindowRect` は `SetWindowPos` の前に更新する。

### 既知の制限
- 回転時、子ウィンドウは画像を囲む矩形になるので、四隅の画像の外は黒になる。
- ビューの上に重なって表示される WPF の要素（自動で隠れるメニューなど）は、子ウィンドウの下に隠れる。
- シェーダーが使えないときの copy-fallback は拡大縮小しない。

## 直近で実施済みの変更（2026-12-01）: HDR ズーム・パン修正

### 問題
WPF の HwndHost の HWND は祖先の RenderTransform（ズーム・パン）に追従しない。
`OnWindowPositionChanged` はレイアウト変化（ウィンドウリサイズ等）では呼ばれるが、RenderTransform 変化では呼ばれない。
そのため HDR 画像のズーム・パンが HWND に反映されず、表示が元の位置・サイズに固定されていた。
また `OnWindowPositionChanged` でのプレゼントが UI スレッドをブロックして、ウィンドウを閉じてもアプリが終了しない症状があった。

### 修正内容（5ファイル）
1. **`HdrSwapChainHost.cs`**
   - `BuildWindowCore` で `_parentHwnd = hwndParent.Handle` を保存。
   - `OnWindowPositionChanged` を `UpdateHwndFromVisualTransform()` を呼ぶだけにシンプル化。
   - `UpdateHwndFromVisualTransform()` を新規追加：`PointToScreen` → Win32 `ScreenToClient` → `SetWindowPos` で HWND を視覚サイズ・位置に再配置。サイズが変わった場合は `BeginInvoke` で非同期にプレゼントを予約（`IsLoaded` チェックで閉じるバグも修正）。
   - Win32 P/Invoke は CsWin32 (`Windows.Win32.Foundation`) を使わず `DllImport` で直書き（`_wpftmp.csproj` ビルドエラー回避のため）。
2. **`HdrSwapChainImageContentControl.cs`** — `NotifyRenderTransformChanged()` を追加（`_host.UpdateHwndFromVisualTransform()` を呼ぶ）。
3. **`ImageViewContentStrategy.cs`** — `NotifyRenderTransformChanged()` を追加（HDR コントロールのみ転送）。
4. **`ViewContent.cs`** — `NotifyRenderTransformChanged()` を追加（strategy が Image 系のときのみ転送）。
5. **`PageFrameContent.cs`** — `ViewTransform_TransformChanged`（Scale/Angle/Point すべて）と `ViewBaseScaleTransform_ScaleChanged` に `NotifyRenderTransformChanged` 呼び出しを追加。

### ビルドの注意
フル依存ビルドで SevenZip が `netstandard2.0` ターゲットのエラーを出すことがある（キャッシュがあれば通過する）。
NeeView 本体だけビルドする場合は以下を使う。
```
dotnet build NeeView/NeeView.csproj -c Debug -p:Platform=x64 -p:BuildProjectReferences=false
```

## 直近で実施済みの変更（2026-12-01 追記）: ページ切替時ズーム・パンリセット

### 問題
コンテナ（`PageFrameContent`）は4つが使い回されて、画像 1→5→9 / 2→6→10 / 3→7→11 / 4→8→12 と循環する。
コンテナに紐づく `PageFrameTransformAccessor._source` にズーム・パン値が保持されるため、次のページ切替後も前ページの値が残っていた。

### 修正内容（2ファイル）
1. **`PageFrameTransformAccessor.cs`** — `ResetPerSlotTransform()` を新規追加。
   - `_source.SetPoint(0, 0)` で per-slot パンをリセット。
   - `_scaleSource == _source`（`IsScaleLocked=false`、スケールが per-slot）のときのみ `_source.SetScale(1.0)` でリセット。
   - `IsScaleLocked=true` のときスケールは `_share`（全コンテナ共有）なので触れない。
2. **`PageFrameContent.cs`** — リセットのトリガを2か所に追加。
   - `SetSource` の `pageRangeChanged` 検知: コンテナが別ページにリサイクルされたときのリセット（`CreateElementScale()` より前）。
   - `Activity_IsSelectedChanged` ハンドラ: `_activity.IsSelected` が `false` になった（ページ切替で表示対象から外れた）タイミングでリセット。これにより、コンテナが同じページのまま選択解除→再選択されたときもズーム・パンがデフォルトに戻る。

## 直近で実施済みの変更（2026-11-30）
1. `ViewContent` のHDR旧フレーム維持条件を設定値依存から実スクロール状態依存へ変更。
	- `_context.IsReadyToPageMove` -> `_context.ViewScrollContext.IsScrolling()`
2. `HdrSwapChainImageContentControl` の安定出力待ち閾値を緩和。
	- `RequiredStablePresentedOutputFrames: 2 -> 1`
3. watchdogは強制コミットしない方針を維持（HANDOVER方針準拠）。
4. `BrushImageContentControl.CreateTarget`: `Stretch.Fill` → `Stretch.Uniform`。
	- Suppress 経路（前の制御が HDR、次が PNG）で縦長画像がランドスケープコンテナに引き伸ばされるアスペクト比崩れを修正。
5. `HdrSwapChainImageContentControl.CreateTarget` の `_fallbackRectangle`: 常に `Stretch.Uniform` を使用するよう変更。
	- `initialPreferHdrPresentation ? Stretch.Uniform : Stretch.Fill` の条件式を撤去。コンストラクタの実行順序上 `_preferHdrPresentation` は `CreateTarget` 時点でセットされておらず、HDR モードでも `Stretch.Fill` になっていた。
6. `ViewContent.SetSource` の `pageChanged` ガード: `_strategy` のクリアを削除し、`Content = null` のみ残すよう修正。
	- `_strategy` を null にすると `OnSourceChanged` → `strategy.OnSourceChanged()` → `RequestLoadViewSource()` の経路が途絶え、リサイクルコンテナで HDR JPEG がロード中から進まなくなる回帰が発生したため。
	- `Content = null` だけで `DataState.None` の "Keep previous image frame" ブランチの誤画像返しは防止できる（`Content is FrameworkElement` が false になるため）。

## 次エージェントへの最短指示（コピー用）
以下をそのまま次エージェントへ渡すこと。

1. [HDR_DEBUG_HANDOFF_2026-11-30.md](HDR_DEBUG_HANDOFF_2026-11-30.md) を最初に読む。
2. 2026-12-01 のズーム・パン修正（上記）は実装済み。動作確認は実機で行うこと。
3. 高速 HDR+SDR 混在ナビゲーションを再現後、以下を実行して最新ログを再抽出する。
	- `./tools/HdrDiag/Extract-HdrTimeline.ps1 | Tee-Object -FilePath artifacts/hdrdiag/_latest_extract_repro_agent_followup.txt`
4. 抽出サマリで以下を確認する。
	- `HDR transition committed reason=ready` が増えているか（HDRGEN 世代が正常に流れているか）
	- `Suppress swapchain continuation for non-ready HDR source` の件数と時系列
	- `aspect-mismatch-warning` が出ていないか
5. 次の実装優先順（P1）に従う。
	- 「ベース先出し経路の抑制」→「Host/Fallback可視連続性改善」の順を守る。
6. watchdog強制コミットは禁止（forcedCommit=false方針を維持）。
7. ビルド確認は `dotnet build NeeView/NeeView.csproj -c Debug -p:Platform=x64 -p:BuildProjectReferences=false` を使う。

## 目的
HDR切替で発生する黒ベタ、旧フレームちらつき、輝度ちらつきを抑止し、品質優先で表示一貫性を確保する。

## 進捗サマリ（2026-11-30時点）
- P0の主要項目は実装済み。
- P1 の SDRフォールバック アスペクト比崩れ（Stretch.Fill 2か所）は解決済み。
- 高速連打時の体感改善は継続中。主因は残P1（Host/Fallback可視連続性、ベース先出し抑制）に残っている可能性が高い。

### 実装済み（P0）
1. 420ms閾値分岐を撤去し、HDR読込中は現フレーム維持へ変更。
2. 遷移コミットはReadyForDisplay相当へ一本化。
3. watchdog強制コミットを停止し、監視ログ用途へ変更。
4. 遷移世代ログ（HDRGEN）を追加し、遅延イベントの可視反映抑止を導入。
5. 非アクティブcontainerでの可視コミットを抑止（inactive-commit-suppressed）。
6. HDR表示時にPageMoveType.Fade経路を使わずScroll系へ固定。
7. 遅延MoveToに要求世代ガードを追加し、古い非同期要求のUI実行を抑止。

### 実装済み（P1 一部）
1. `BrushImageContentControl` / `HdrSwapChainImageContentControl._fallbackRectangle` の `Stretch.Fill` を `Stretch.Uniform` へ変更し、SDRフォールバック表示のアスペクト比崩れを解消。
2. `ViewContent.SetSource` の `pageChanged` ガードで `Content = null` のみ実施（`_strategy` は保持）し、リサイクルコンテナでの誤画像表示とロードスタックの両方を解決。

### 現時点の評価
1. reason=watchdogコミットは抑止できている。
2. 体感上の「過去画像が合間に見える」症状は依然として残る。
3. 次はP1を前倒しし、ベース先出し抑制とHost/Fallback連続性を優先して詰めるべき。

## 対象範囲
- 対象: HDR画像のページ切替時の表示制御
- 対象: HostとFallbackの表示制御、遷移コミット条件、要求世代管理
- 非対象: HDRでもpreviousOverlayを有効化する案（バグ再導入リスクのため除外）

## 現状課題の整理
- ms閾値判定（420ms）では実際の準備完了状態を表せない。
- 未準備状態での強制コミットが、黒ベタや不自然な切替体感を誘発する。
- ベース先出し後にHDR化する経路は、明るさの段差として知覚される。
- 連続入力時は、次画像未準備のまま次の次画像へ進み、未完成フレームが混入しやすい。

## 品質優先の基本方針
1. 表示ゲートを1つに固定する。
2. 表示更新条件は、最新要求がHDR表示準備完了であることのみとする。
3. 準備未完了なら、現在表示フレームを維持する。
4. 途中段階の見た目を優先して前進しない。

## 表示ゲートの採用方針
採用する唯一の表示ゲート: ReadyForDisplay相当の判定。

理由:
1. Present完了はGPU提出完了であり、視覚安定を保証しない。
2. FirstFramePresentedは初回提示可能の合図で、安定表示保証としては弱い。
3. ReadyForDisplayは本来、表示してよい段階を示す責務に最も近い。
4. 遷移コミットは表示操作であり、判定そのものとは分離すべき。

## 高速と低速の定義（ms依存を廃止）
- 低速: 最新要求がReady到達前に次要求が来ない状態。
- 高速: 次画像がReady未到達のうちに、より新しい要求世代が到着する状態。

補足:
- 同じ入力間隔でも、デコード、payload、GPU、色空間適用の進捗次第で高速状態は発生しうる。

## 要求世代モデル
- 各Present要求に世代IDを付与する。
- 可視化対象は常に最新世代のみとする。
- 旧世代が後からReadyになっても表示に昇格させない。
- 旧世代の遅延イベントは観測対象に残しつつ、可視反映は無効化する。

## 表示ポリシー
1. 最新世代がReadyになるまで、現在表示を維持する。
2. 最新世代がReady到達時のみ、遷移コミットを行う。
3. Ready未到達での強制前進は行わない。
4. ベース先出しして後でHDR化する表示は行わない。
5. HostとFallbackはギャップ回避を優先し、切替瞬間の可視連続性を保証する。

## watchdogの再定義
- 目的を強制コミットから状態監視へ変更する。
- watchdog超過時の動作:
1. 強制表示更新しない。
2. 当該世代を失効候補として扱う。
3. 最新世代へ追従し、現在表示維持を継続する。
4. 診断ログを増やし、ボトルネック箇所を特定可能にする。

## 受け入れ基準
1. 黒ベタが切替中に可視化されない。
2. 旧フレームの一瞬復帰が発生しない。
3. ベース先出し後HDR化による輝度ちらつきが発生しない。
4. 高速連打時でも、表示は常に最新Ready世代へ単調遷移する。
5. 低速時と高速時で、表示ルールが同一である。

## 今後の実装タスク

### P0: 表示判定の単一化（完了）
1. 420ms閾値分岐を廃止し、準備状態ベース判定へ置換する。
2. 表示コミット条件をReadyForDisplay相当に一本化する。
3. Present完了、FirstFramePresented、watchdogを表示ゲートとして使わないよう整理する。

### P0: 要求世代の厳格化（完了）
1. 最新世代以外のReady通知を可視化に使わないガードを追加する。
2. 旧世代の遅延イベントを無害化し、ログのみ残す。
3. 連続要求時の失効処理とリソース解放順を明確化する。

### P0: watchdog動作変更（完了）
1. watchdog強制コミットを停止する。
2. watchdogはタイムアウト観測と失効判定支援へ用途変更する。
3. watchdog発火時に、現在表示維持と最新世代追従の確認ログを出す。

### P1: HostとFallbackの可視連続性改善（最優先）
1. 可視切替時にギャップが生じない状態遷移へ見直す。
2. 短時間オーバーラップ許容を含め、黒ベタ不可視を優先する。
3. 初期表示時と世代更新時の両方で連続性を検証する。

### P1: ベース先出し経路の抑制（最優先）
1. payload未準備時の先行表示を品質優先モードで抑止する。
2. HDR準備完了前は現フレーム維持を徹底する。

### P2: 制御再利用の検証
1. コントロール再生成コストを計測し、CPU生成コストとHost初期化窓を分離評価する。
2. 再利用案を導入する場合は、世代混線と縦横比不整合の回帰試験を先行実施する。
3. 再利用の有無は計測結果で判断し、主因でなければ後回しにする。

## ログと計測の追加要件
1. 世代IDごとに、要求、Ready、失効、可視コミットを追跡可能にする。
2. watchdog発火時に、強制表示が行われていないことを明示する。
3. 現在表示世代と最新要求世代の差分を常時追える形式にする。
4. 失効した世代の遅延Ready件数を集計可能にする。

## 実装順序の推奨
1. ベース先出し抑制（P1）
2. HostとFallback連続性改善（P1）
3. 高速連打ログで可視逆行の有無を検証
4. 再利用最適化の要否判断（P2）

## リスクと回帰観点
- リスク: 表示更新が厳格化され、見かけ上の切替遅延が増える可能性。
- リスク: 世代ガード不備で最新表示が更新されない停止状態。
- 回帰観点: 縦横比崩れ、旧フレーム復帰、黒ベタ、過剰な遅延。

## テスト観点
1. 低速単発切替
2. 低速連続切替
3. 高速連打切替
4. HDRと非HDR混在切替
5. payload準備遅延を伴う切替
6. Host再生成直後の初回表示

## 次セッションへの指示文（コピー用）
以下を次セッション冒頭で実行すること。

1. [HANDOVER.md](HANDOVER.md) と [HDR_DEBUG_HANDOFF_2026-11-30.md](HDR_DEBUG_HANDOFF_2026-11-30.md) を読む。P0 と「P1 一部（Stretch.Uniform）」は完了扱い。
2. 残P1 の実装順は「ベース先出し抑制」→「Host/Fallback可視連続性改善」の順を守る。
3. watchdogを表示強制トリガへ戻さない（forcedCommit=false維持）。
4. 未Ready世代を暫定表示しない。
5. HDRでもpreviousOverlay有効化案は採用しない。
6. 変更後は `dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal` を実行する。
7. 高速 HDR+SDR 混在ナビゲーションを再現し、`powershell -ExecutionPolicy Bypass -File .\\tools\\HdrDiag\\Extract-HdrTimeline.ps1` を実行する。
8. PR説明には、体感評価とログサマリ（ready/watchdog、HDRGEN、inactive-commit-suppressed、aspect-mismatch-warning）を必ず添付する。

## 備考
- 品質優先モードでは、未準備フレームを無理に見せないことを最優先とする。
- 進行保証は表示更新ではなく、最新世代追従と状態可観測性で担保する。