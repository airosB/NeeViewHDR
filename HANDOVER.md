# HANDOVER

## 関連ドキュメント
- 実装開始前の初期条件、ログ運用、再現手順、最初の着手順: [HANDOVER_BOOTSTRAP.md](HANDOVER_BOOTSTRAP.md)

## 直近で実施済みの変更（2026-12-07）: P2 の計測、シェーダーの共有、最初の準備の前倒し

### 状態
- 計測用のログ（`HDRPERF:`）と集計スクリプトを追加し、実機で計測した（下記）。
- シェーダーの共有、デバイスとシェーダーの前倒しの作成、起動時の確認のデバイスの引き継ぎを実装した。いずれも実機確認済み。

### 計測の方法
- `HDRPERF:` の行は、どれも同じ時計の経過時間（`t=`、ミリ秒）で始まり、`ctrl=`（コントロールの id）でつながる。出している場所は `PageFrameBox.MoveTo` / `MoveToCore`（`move`、`move-done`）、`ImageViewContentStrategy`（`create`、`committed`）、`HdrSwapChainImageContentControl`（`ready`）、`HdrSwapChainHost`（`build-window`、`present`（最初の 3 回）、`shown`、`hold-release`、`prewarm`）。
- 集計: `powershell -ExecutionPolicy Bypass -File .\tools\HdrDiag\Summarize-HdrPerf.ps1 -Detail`。いちばん新しいログ 1 本だけを読むので、条件（ゆっくり、連打など）ごとにアプリを起動し直して取る。
- `prefetched` は、ページ移動の操作より 20ms（`-PrefetchMarginMs`）以上前に作られていたコントロールの数。同じキー操作の中で作られたコントロールは `move` の行より 1ms ほど前の時刻になるので、差が小さいものは先読みに数えない。

### 計測結果（2026-12-07、Debug、4080x3072 の Ultra HDR JPEG を 1 秒ごとに 27 回ページ送り）
- キーを押してから次の子ウィンドウが見えるまで: 中央値 43ms、P90 47ms。
- コントロールは先読みでは作られていない。27 回とも、ページ送りのキー操作の中で作られていた。画像のデコードは先読みで済んでいて、読み込み待ち（`request -> selection switched`）は中央値 1.4ms。つまり 43ms のほぼすべてが、コントロールを作ってから最初の絵を出すまでの時間。
- 内訳（中央値）:
  - `BuildWindowCore` が呼ばれるまでの待ち: 約 5ms
  - 子ウィンドウの作成（`CreateWindowEx`）: 約 1ms
  - シェーダーのコンパイル: 約 11ms（毎回同じものを 2 本コンパイルしていた）
  - テクスチャの作成: 約 20ms（`CopyPixels` で BGRA 約 50MB とゲインマップ約 12MB を配列にコピーし、`CreateTexture2D` で GPU に送る。コピーと転送の内訳は未計測）
  - スワップチェーンの作成: 約 4ms
  - `Present()`: 約 1ms
- 最初の 1 回だけ、デバイスの作成に 78ms、表示までに 220ms かかった（デコード待ちは別に 540ms）。
- `committed` が 27 回中 23 回なのは、4 つのコンテナに最初に入ったコントロールには前のコントロールが無く、切り替えの確定を通らないため。異常ではない。

### 判断
- コントロールを使い回して減らせるのは、シェーダー、子ウィンドウ、スワップチェーン、最初の待ちを合わせて約 20ms。テクスチャの 20ms は画像ごとにかかるので、使い回しても残る。
- 減らせる分の半分以上はシェーダーのコンパイルで、これは使い回しをしなくても共有すれば消せる。使い回しには世代の混線と縦横比のずれが再発するおそれがあるので、**コントロールの使い回しは見送り**、シェーダーの共有を先に行った。

### 1. シェーダーの共有（`HdrSwapChainHost.cs`）
- 頂点シェーダー、ピクセルシェーダー、サンプラーを `SharedShaderPipeline` にまとめ、共有のデバイス（`_sharedDevice`）と同じ寿命で 1 回だけ作る（`GetOrCreateSharedShaderPipeline`）。定数バッファは描画ごとに中身を書き換えるので、従来どおりホストごとに持つ。
- `ReleaseDevice` では共有のシェーダーを捨てない。捨てるのは共有のデバイスを捨てるときだけ。
- ログ: `HDR: Shader pipeline initialization result=..., sharedCompiled=True|False`。`HDRPERF: ... build-window ... compile=` は、その場でコンパイルしたときだけ 0 より大きくなる。

### 2. 最初の準備の前倒し（`HdrSwapChainHost.Prewarm`、`MainWindow`、`PageFrameContext`）
- HDR 表示が有効なら、起動が終わった直後（`MainWindow_ContentRendered` の `StartupLog.Finish()` のあと）に、別のスレッドで共有のデバイスとシェーダーを作り始める。起動後に「HDR 表示を有効にする」をオンにしたときも始める（`PageFrameContext`）。1 回だけ動く。
- 起動の途中には割り込ませない。最初の案ではブックを開くとき（`PageFrameContext` のコンストラクタ）に始めていたが、起動中にブックを開くと起動処理と重なるのでやめた。
- 前もって作ったデバイスは、子ウィンドウが無くなっても捨てずに持つ（`_isSharedDeviceRetained`）。HDR 表示をオフにしたときは `ReleaseRetainedDeviceIfUnused` で捨てる（使っている子ウィンドウがあれば、最後の 1 つが無くなったとき）。オンに戻すと、もう一度準備する。
- 最初の画像のほうが先に来たときは、UI スレッドの `InitializeDevice` が `_sharedDeviceLock` で準備の終わりを待つ。待つ時間は自分で作る場合と変わらない。
- ログ: `HDRPERF: t=... prewarm device=... shader=... total=...`。

### 3. 起動時の確認のデバイスを引き継ぐ（`TrueHdrPresentationProbe`、`HdrSwapChainHost.TryAdoptDevice`）
- 起動中の `TrueHdrPresentationProbe` は、形式を調べるために D3D11 のデバイスを作る（約 184ms）。以前はすぐ捨てて、前倒しの準備でもう一度作っていた（約 83ms）。
- HDR 表示で使えるデバイス（`IsReadyForSwapChainPath`）なら、捨てずに共有のデバイスとして引き継ぐ。引き継いだデバイスは、起動が終わるまで捨てない。
- probe は設定を読み込む前に動くので、この時点では HDR 表示を使うかどうか分からない。起動が終わった時点で HDR 表示がオフなら、`ReleaseRetainedDeviceIfUnused` で捨てる。
- ページ送りの速さは変わらない（前倒しの準備は、最初の画像より 3 秒以上前に終わっていた）。減るのは、裏で 2 個目のデバイスを作る処理、二重に持つドライバーのメモリ、起動中にデバイスを捨てる時間（約 20ms）。起動直後にすぐ画像が来たときには、最初の表示も速くなる。
- ログ: `HDR: Adopted the probe device as the shared device.`、`HDR: Released the retained shared device because HDR display is disabled.`。引き継げていれば、`prewarm` の `device=` はほぼ 0 になる。

### 実機での確認（2026-12-07、1 と 2）
- 表示の崩れなし。27 回ともシェーダーの経路（`HDRPATH: mode=shader-ultrahdr`）で描かれ、`build: shader compile` は 27 回とも 0。
- キーを押してから次の子ウィンドウが見えるまで: 中央値 43.2ms から 33.3ms、P90 47.2ms から 37.9ms。
- 最初の 1 回の表示まで（`selection switched -> shown`）: 219ms から 121ms。前倒しの準備（デバイス 83ms、シェーダー 17ms）は、最初のコントロールを作る 575ms 前に終わっていた。
- 起動が終わった直後に準備を始める版: `StartupLog.Finish` の直後に `prewarm` が始まり、102ms で終わった。最初のコントロールを作ったのは、その 3 秒以上あと。この回は 9 回のページ送りで、テクスチャの作成（触っていない処理）も 21ms から 36ms に遅くなっていたので、ほかの負荷が重なっていた可能性がある。

### 実機での確認（2026-12-07、3）
- HDR 表示がオンで起動: probe のデバイスを引き継ぎ、`prewarm` は `device=1.2ms`（以前は 83.8ms）、シェーダーを入れて合計 21ms で終わった。27 回のページ送りで、キーを押してから見えるまでは中央値 33.6ms、P90 38.2ms（2 と同じ）。表示の崩れなし。
- HDR 表示がオフで起動: `StartupLog.Finish` の直後に `Released the retained shared device` が出て、デバイスを捨てた。
- 起動も約 20ms 速くなった。以前は probe の最後でデバイスを捨てる処理が起動の途中で走り、`TrueHDR probe: D3D11CreateDevice end` から `TrueHDR probe done` まで 20〜27ms かかっていた。今は 3〜4ms。オフで起動した場合も、捨てるのは起動が終わったあとになる。
- 28 回のページ送りのうち 1 回は PNG（SDR）だったので、HDR の子ウィンドウは作られていない。異常ではない。

### 残っていること
- テクスチャの作成（約 20ms）。減らすなら、まずコピーと GPU への転送のどちらが重いかを測る。そのうえで、次のページのテクスチャを先に作る、毎回の大きな配列の確保をやめる、などを検討する。

## 直近で実施済みの変更（2026-12-03）: 切り替え時の隙間をなくす（実機確認済み）

### 状態
- 実機確認済み。HDR→HDR の切り替えで、読み込み中の画面・前に表示した PNG・黒い画面のいずれも見えなくなった（スロー撮影で確認）。
- 2026-12-02 の子ウィンドウの作り直し、ページ削除まわり（下記）も実機確認済み。
- `HdrSwapChainHost.cs` と `tools/HdrDiag/Extract-HdrTimeline.ps1` の変更は未コミット（2026-12-03 時点）。

### 1. HDR 表示では「表示準備ができてからページを移動する」を常に有効にする（コミット `4838e6208`）
- 症状: HDR→HDR の切り替えで、ImgA と ImgB の間にグレーで縦長の読み込み中の画面が見える。
- 原因: `PageFrameBox.MoveTo` の「次のコンテナの読み込みが終わるまで選択を切り替えない」分岐（`HDRDBG: Delay selection switch ...`）は `PageFrameContext.IsReadyToPageMove` が true のときしか通らない。`BookConfig.IsReadyToPageMove` の既定値は false なので、読み込み前に次のコンテナが選ばれ、読み込み中の画面が見えていた。
  - 縦長なのは、大きさが分かる前のページは `PageContent.UndefinedSize`（初期値 `DefaultSize = 480x640`）で配置されるため。
- 修正: `PageFrameContext.IsReadyToPageMove` を `(Book.IsReadyToPageMove || Image.Standard.IsHdrDisplayEnabled) && !Book.IsPanorama` にした。HDR 表示の切り替え時にも `IsReadyToPageMove` の変更を通知する。
- 副作用: HDR 表示中は、読み込みが遅い画像でページ送りが待たされる（方針どおり）。読み込み中の画面にファイル名と進捗表示が出なくなる（`showProgress = !IsReadyToPageMove`）。

### 2. 前の子ウィンドウを、次の子ウィンドウが絵を出すまで残す（`HdrSwapChainHost.cs`「切り替え中の子ウィンドウの引き継ぎ」）
- 症状: 切り替えの一瞬、ImgA・ImgB と関係のない、同じフォルダーの PNG が裏に見える。見えた PNG は、そのセッションで最後に SDR 表示した画像だった（ログで確認）。
- 原因: 親ウィンドウ（WPF のメインウィンドウ）は `WS_CLIPCHILDREN` 付きなので、子ウィンドウが重なっている部分は WPF が描き直さない。そこには子ウィンドウが乗る前に最後に描いた絵が残る。前の子ウィンドウが隠れてから次の子ウィンドウが最初の絵を出すまでのあいだ、それが見えていた。
- 修正:
  - 隠れようとした子ウィンドウは、その位置で最後の絵のまま残す（`TryBeginHold`）。きっかけは、`WM_WINDOWPOSCHANGING` の `SWP_HIDEWINDOW`（フラグを外す）、表示位置が空になるとき（描き直す前に止める）、`Dispose` / `DestroyWindowCore`（スワップチェーンとウィンドウを壊さずに残し、あとで `ReleaseHeldHost` で解放する）の 3 つ。
  - 残しているあいだは、位置の追いかけと描き直しを止める。同時に残すのは 1 つだけ。
  - 隠すタイミング（`OnHoldRendering`）:
    - 次の子ウィンドウが絵を出した状態で表示されてから 2 フレーム後（`next-shown`）。
    - 次の子ウィンドウがすでに表示されているときも、すぐには隠さず 2 フレーム残す（`overlap`）。Present が終わっても DWM が画面に出すのは次の更新なので、同じフレームで隠すとどちらの子ウィンドウも無い瞬間ができる。新しい子ウィンドウは上に出しておく。
    - 絵を出す前の子ウィンドウが、見えているコンテナの中に 4 フレーム続けて無いとき（`no-pending`。次が SDR 画像のときなど）。
    - 上限 90 フレーム（`timeout`）、待避用のウィンドウに移されたとき（`reparented`）、そのコンテナがまた表示されたとき（`visible-again`）。
  - 隠すときは、どいた範囲を親ウィンドウに `InvalidateRect` する。
  - HwndHost の `ShowWindowAsync(SW_HIDE)` は遅れて届くので、作った直後の Hidden のときの要求が表示後に届く。WPF 側で `IsVisible` が true のときの `SWP_HIDEWINDOW` は古い要求として無視する（`HDRHOLD: stale hide ignored`）。これが無いと、新しい子ウィンドウが自分自身を残す状態に入ってしまう。
  - 一度絵を出した子ウィンドウが見えない位置に移るときは、描き直さずに 0x0 にするだけにする（描き直して Present すると、0x0 になる前にその絵が出ることがある）。

### 3. 親ウィンドウの `WS_CLIPCHILDREN` を外す（標準で有効）
- 2 だけでは、切り替えの瞬間に黒い画面が短く出て、細かな明滅に見えた。`WS_CLIPCHILDREN` を外すと WPF が子ウィンドウの下も描くようになり、古い絵も黒い画面も見えなくなった（実機で比較済み）。
- HDR の子ウィンドウを最初に作るとき（`BuildWindowCore`）に外す。一度外したら、HDR 表示をやめても戻さない。
- 付けたままにしたいときは `NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN=1`（AppContext: `NeeView.HdrParentKeepClipChildren`）。付けたままだと黒い画面の明滅が出る。
- 外すと、ほかの子ウィンドウ（動画再生など）の上に WPF が描いてしまうおそれがある。依頼者は動画再生を使わないので許容済み。動画再生は未確認（この環境では WPF の MediaPlayer が `InvalidWmpVersionException` で再生できず、今回の変更とは関係なく失敗している）。

### 4. Present の前に子ウィンドウの位置と大きさを決める
- `PresentCurrentBitmap` で `ApplyWindowRect` を `Present` より先に呼ぶようにした。先に Present すると、最初の絵は 0x0 のウィンドウに向けたものになる。
- これだけでは黒い画面の明滅は消えなかった（3 が必要）。理屈として正しいので残している。

### 既知の制限
- HDR→SDR の切り替えでは、前の HDR 画像が 4 フレームほど SDR 画像の上に残る。
- 縦横の形が違う切り替えでは、前の画像が新しい画像の外側に 2 フレームだけ見えることがある（実機では気にならなかった）。
- `WS_CLIPCHILDREN` を外す前に描かれた古い絵は残るので、起動後の最初の画像ではちらつくことがある（標準の設定では、実機で観察されなかった）。

### ログ
- `HDRHOLD:` で始まる行。`Extract-HdrTimeline.ps1` の抽出対象に追加済み。
  - `begin reason=hide|empty-rect|dispose|destroy, ... newerShown=True|False`
  - `release reason=next-shown|overlap|no-pending|timeout|reparented|visible-again|replaced|new-request`
  - `stale hide ignored`、`visible-changed`、`destroy deferred`、`parent WS_CLIPCHILDREN removed`、`parent has no WS_CLIPCHILDREN`
- `HDRDBG: ApplyWindowRect` に `hwnd`、`shown`、`latest`（いちばん新しく表示された子ウィンドウか）を追加した。
- 確認の目安: HDR→HDR の切り替えでは `release reason=overlap` または `next-shown` になる。`timeout` は 0 件が正常。

## 直近で実施済みの変更（2026-12-02）: ページ削除まわり（実機確認済み）

### 画像の削除後に次のページへ移らない（コミット `1ceb6e75a`）
- `BookPageActionControl` の削除後の移動で `PageFrameBox.MoveTo(..., forceSelection: true)` を使う。HDR 表示中でも、読み込み完了を待たずに選択を切り替え、`KeepOnlyContainerVisible(next)` で前のコンテナを隠す（`HDRDBG: Force selection switch for page deletion`）。
  - 「準備ができていない世代は表示しない」方針の例外。削除後に前のコンテナ（グレー）が残るのを避けるため。
- 削除されたページの位置は、`page.Index`（削除前の値が残っている）を `Pages.Count - 1` で丸めて使い、番号が詰まったあとの「次のページ」に着地させる。
- 削除対象のコンテンツを含むコンテナは Replace に上げ、廃棄済みのコンテンツへの `SetSource` を防ぐ。

### 削除を元に戻すコマンド（コミット `f24c69c2a`）
- `UndoDeleteFileCommand` を追加（`FileOperation`、`FileIO`、各言語の文言）。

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

## 直近で実施済みの変更（2026-12-02）: HDR 子ウィンドウの作り直し（実機確認済み）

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

注: この節の `UpdateHwndFromVisualTransform()`（`SetWindowPos` で子ウィンドウをズーム後の大きさに広げる方式）は、2026-12-02 の子ウィンドウの作り直しで置き換えられている。経緯として残している。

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

1. この HANDOVER の「2026-12-07」と「2026-12-03」の節を最初に読む。
2. 2026-12-03 までの変更はすべて実機確認済み。P1（ベース先出しの抑制、Host/Fallback の可視連続性）も、実機で問題が見えない状態になっている（「進捗サマリ」参照）。
3. 高速 HDR+SDR 混在ナビゲーションを再現後、以下を実行して最新ログを再抽出する。
	- `./tools/HdrDiag/Extract-HdrTimeline.ps1 | Tee-Object -FilePath artifacts/hdrdiag/_latest_extract_repro_agent_followup.txt`
4. 抽出サマリで以下を確認する。
	- `HDR transition committed reason=ready` が増えているか（HDRGEN 世代が正常に流れているか）
	- `Suppress swapchain continuation for non-ready HDR source` の件数と時系列
	- `aspect-mismatch-warning` が出ていないか
	- `HDRHOLD: release reason=` が HDR→HDR で `overlap` / `next-shown` になっているか、`timeout` が出ていないか
5. 子ウィンドウの引き継ぎ（`HDRHOLD`）と、親ウィンドウの `WS_CLIPCHILDREN` を外す処理を壊さない。どちらかを外すと、切り替え時に古い SDR 画像や黒い画面が見える症状が戻る。
6. watchdog強制コミットは禁止（forcedCommit=false方針を維持）。
7. ビルド確認は `dotnet build NeeView/NeeView.csproj -c Debug -p:Platform=x64 -p:BuildProjectReferences=false` を使う。

## 目的
HDR切替で発生する黒ベタ、旧フレームちらつき、輝度ちらつきを抑止し、品質優先で表示一貫性を確保する。

## 進捗サマリ（2026-12-03時点）
- P0 は完了。
- P1 の SDRフォールバック アスペクト比崩れ（Stretch.Fill 2か所）は解決済み。
- P1 の残り 2 項目は、2026-12-03 の変更で実機上の症状が見えなくなった。
  - Host/Fallback の可視連続性: 子ウィンドウの引き継ぎと `WS_CLIPCHILDREN` の除去で、切り替え時の隙間（古い絵、黒い画面）が無くなった。
  - ベース先出しの抑制: HDR 表示では読み込み完了まで選択を切り替えず、新しいコントロールの代わりの画像（SDR）が見えている間も前の子ウィンドウが上を覆っているので、実機では SDR が先に出る見え方にならない。代わりの画像の表示そのものはコード上残っている（`HdrSwapChainImageContentControl.CreateTarget`）。
- 残っているのは「既知の制限」（2026-12-03 の節）。P2 は 2026-12-07 に計測し、コントロールの使い回しは見送ってシェーダーの共有などを行った（実機確認済み）。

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

### 実装済み（P1 2026-12-03）
1. HDR 表示では `IsReadyToPageMove` を常に有効にし、読み込み中の画面を見せない。
2. 前の子ウィンドウを、次の子ウィンドウが絵を出すまで残す（`HDRHOLD`）。
3. 親ウィンドウの `WS_CLIPCHILDREN` を外す。

### 現時点の評価（2026-12-03）
1. reason=watchdogコミットは抑止できている。
2. 「過去画像が合間に見える」「読み込み中の画面が見える」「黒い画面が明滅する」症状は、実機のスロー撮影で見えなくなった。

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

### P1: HostとFallbackの可視連続性改善（2026-12-03 実機上は解消）
1. 可視切替時にギャップが生じない状態遷移へ見直す。
2. 短時間オーバーラップ許容を含め、黒ベタ不可視を優先する。
3. 初期表示時と世代更新時の両方で連続性を検証する。

### P1: ベース先出し経路の抑制（2026-12-03 実機上は解消、コード上の代わりの画像は残る）
1. payload未準備時の先行表示を品質優先モードで抑止する。
2. HDR準備完了前は現フレーム維持を徹底する。

### P2: 制御再利用の検証（2026-12-07 計測済み、使い回しは見送り）
1. コントロール再生成コストを計測し、CPU生成コストとHost初期化窓を分離評価する。（計測済み。「2026-12-07」の節）
2. 再利用案を導入する場合は、世代混線と縦横比不整合の回帰試験を先行実施する。（使い回しは見送ったので不要）
3. 再利用の有無は計測結果で判断し、主因でなければ後回しにする。（使い回しで減るのは約 20ms で、うち約 11ms はシェーダーの共有で消せるため見送り）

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

1. [HANDOVER.md](HANDOVER.md) の「2026-12-03」の節を読む。P0 と P1 は完了扱い（P1 は実機上の症状が解消した状態）。
2. 子ウィンドウの引き継ぎ（`HDRHOLD`）と、親ウィンドウの `WS_CLIPCHILDREN` を外す処理を維持する。
3. watchdogを表示強制トリガへ戻さない（forcedCommit=false維持）。
4. 未Ready世代を暫定表示しない。
5. HDRでもpreviousOverlay有効化案は採用しない。
6. 変更後は `dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal` を実行する。
7. 高速 HDR+SDR 混在ナビゲーションを再現し、`powershell -ExecutionPolicy Bypass -File .\\tools\\HdrDiag\\Extract-HdrTimeline.ps1` を実行する。
8. PR説明には、体感評価とログサマリ（ready/watchdog、HDRGEN、inactive-commit-suppressed、aspect-mismatch-warning）を必ず添付する。

## 備考
- 品質優先モードでは、未準備フレームを無理に見せないことを最優先とする。
- 進行保証は表示更新ではなく、最新世代追従と状態可観測性で担保する。