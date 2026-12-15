# HANDOVER

## 次のエージェントへの指示（2026-12-15、コピー用）

以下をそのまま次のエージェントに渡す。

1. 最初に読む
   - この HANDOVER の「作業中（2026-12-15）: HDR 表示をオンにしても HDR の絵が出ない不具合」の節（下の 4. の 8 番目）。
   - この HANDOVER の「作業中（2026-12-15）: 新方式を標準にして、旧方式を削除する」の節（下の 4. の 6 番目と 7 番目）。
   - この HANDOVER の「作業中（2026-12-15）: 表示エリアの別ウィンドウ化への対応」の節（下の 4. の 1 番目）。
   - この HANDOVER の「作業中（2026-12-14）: 広色域とゲインマップの読み方の修正」の節（下の 4. より先に依頼者の指示で行った作業）。
   - この HANDOVER の「作業中（2026-12-12）」の節の全体（経緯、実装、実機確認、タイトルの変更への対策、テクスチャの先読み、未対応）。
   - 背景として、「調査中（2026-12-07）」の節の「画面に送られた絵の記録」と「3 回目の実機確認」。黒が出た仕組みの調べ方と結論が書いてある。
   - それより下の節（2026-12-07 以前）は、削除した旧方式（ページごとの子ウィンドウ `HdrSwapChainHost`）の経緯。黒が出た仕組みを調べ直すとき以外は読まなくてよい。旧方式のコードはコミット `aa6bfe2fa` 以前にある。
2. 現在の状態
   - HDR 表示は、表示エリア全体を覆う 1 つの子ウィンドウ `HdrViewPresenter` だけで描く。旧方式（ページごとの `HdrSwapChainHost`）は 2026-12-15 に削除した（実機確認済み）。方式を選ぶスイッチは無い。
   - `HdrWindowTextGuard` は、HDR 表示がオンなら有効。
   - 実機で確認済み: ページ送りの黒と暗転の解消、先読みによるページ移動から Present まで 3〜7ms。
   - 2026-12-15 の「表示エリアの別ウィンドウ化への対応」まではコミット `aa6bfe2fa` までに入っている。「新方式を標準にして、旧方式を削除する」と「HDR 表示をオンにしても HDR の絵が出ない不具合」は未コミット。コミットは依頼者が行うので、エージェントはコミットしない。git のインデックスも触らない。
3. 守ること
   - ページ送りで、子ウィンドウの表示・非表示、重なり順、位置を変えない。画面の切り替えは、同じスワップチェーンへの Present 1 回で行う。
   - 次のページのテクスチャがそろうまで Present しない（前の絵を出したままにする）。準備のできていない絵や、SDR を先に出してから HDR にする表示はしない。watchdog などで表示を強制しない。
   - 親ウィンドウの `WS_VISIBLE` を外す処理を入れない。`HdrWindowTextGuard` を外さない。外すと、タイトルが変わるたびに子ウィンドウが 1 回分合成されず、下の WPF の絵が見える。
   - 待ち時間はフレーム数ではなくミリ秒で決める。依頼者のモニターは 160Hz。
   - UI スレッドでテクスチャを作らない。テクスチャを捨てるのは UI スレッドだけにする（描画の途中で捨てないため）。
   - シェーダーのソースには ASCII 以外の文字を入れない。
   - コードのコメントは自然な日本語にする（依頼者の CLAUDE.md の方針）。
   - 依頼者のモニター（INNOCN GA32V1M、mini-LED。HDR 表示中はローカルディミングを完全には切れない）では、「次の画像が暗く出てから安定する」見え方がある。`HDROUT` で PC の出力の明るさが最初から一定なら、モニター側の反応として追わない。
4. 次の作業（依頼者に優先順位を確認してから始める。決まらなければ上から）
   1. 表示エリアの別ウィンドウ化（`MainViewManager`、`MainViewWindow`）への対応。2026-12-15 に対応済み（実機確認済み）。下の「作業中（2026-12-15）」の節。
   2. モニターの移動（2026-12-15 に、別のモニターに移ったときに出力の色空間と SDR の白を決め直すところまで対応済み。実機確認済み）、Windows 側の HDR のオンとオフ、DPI の変化、デバイスの消失（Present や `CreateTexture2D` の `DXGI_ERROR_DEVICE_REMOVED`）への対応。出力の色空間を確かめ直し、スワップチェーンを作り直す。HDR でないモニターでの扱い（子ウィンドウを隠すか、SDR で出力するか）も決める。
   3. 背景。市松模様、カスタム（画像）の背景、透過画像の下のページの背景（`PageBackgroundSource`）。いまは単色以外は黒で代わりに塗っている。
   4. SDR の白の明るさ。2026-12-14 に対応済み（Windows の「SDR コンテンツの明るさ」に合わせる。実機確認済み）。起動中に Windows の設定を変えたときの追従は、2. と一緒に扱う。
   5. パノラマ表示（複数のコンテナが同時に見える）の確認。
   6. 新方式を標準にする。2026-12-15 に対応済み（実機確認済み）。
   7. 旧方式を削除する。2026-12-15 に対応済み（実機確認済み）。`PageFrameBox`、`PageFrameContainer`、`PageFrameContext` の HDR 表示中の分岐は残した。下の「作業中（2026-12-15）: 新方式を標準にして、旧方式を削除する」の節。
   8. HDR 表示をオフにしてページを移動したあとオンにすると、ページを移動するまで HDR の絵が出ない不具合。2026-12-15 に対応済み（実機確認済み）。下の「作業中（2026-12-15）: HDR 表示をオンにしても HDR の絵が出ない不具合」の節。
   9. 片付けの残り。呼ばれていない CPU の合成（`UltraHdrImageProcessor.TryCreateHdrBitmap` と、それだけが使うキャッシュや表）、`tools/HdrDiag/Extract-HdrTimeline.ps1` の旧方式のタグ（`HDRGEN`、`HDRHOLD`、`HDRTRACE`、`useTrueHdrSwapChain=`）、`PageFrameContainer` などの HDR の分岐のうち新方式で要らないもの（外すなら 1 つずつ実機で確かめる）。
5. ビルド
   - WSL から `dotnet.exe build NeeView/NeeView.csproj -c Debug -p:Platform=x64 -p:BuildProjectReferences=false -nologo -v minimal`。
6. 実機確認
   - 手元では HDR の画面を見られないので、確認は依頼者に頼む。起動の仕方（実行ファイルのフォルダーで PowerShell から）:
     ```powershell
     $env:NEEVIEW_HDR_OUTPUT_PROBE = "1"
     .\NeeViewHDR.exe
     ```
   - ログは `NeeView/bin/x64/Debug/net10.0-windows/win-x64/Profile/Log-1.0.0.txt`。起動ごとに上書きされることも、前回の分に続けて書かれることもある。依頼者が別名で保存していることもある。
   - 依頼者はデータを取るのに時間がかかる。1 回の確認でなるべく多く判断できるよう、必要なログやスイッチを先に入れてから頼む。見てほしいことは具体的に書く。
7. ログの見方
   - `HDROUT: ... frame present=<DWM が出した時刻> nits=[...]`: DWM が送った絵の、ウィンドウ中央の縦の線上の 5 点の明るさ。ページ移動（`HDRPERF: ... move next=`）から `HDRVIEW: present` までに、値が下がった行が無いこと。黒なら 4 前後（NeeView の背景）、前の画像の SDR 版が見えたなら元の値の 2〜5 割になる。
   - `HDRVIEW: present gen= reason= items=[...] texture= render= present=`、`hold ... pending=[...]`、`mode hidden|visible reason=`、`swapchain created|resized`。
   - `HDRTEX: upload source=prefetch|demand ...`、`evict reason=...`。
   - `HDRWIN: settext handled`。ページ送りのあいだに `visible-removed` が出たら、タイトルの対策が効いていない。
   - `tools/HdrDiag/Extract-HdrTimeline.ps1` で上のタグの行を抜き出せる。

## 作業中（2026-12-15）: HDR 表示をオンにしても HDR の絵が出ない不具合（実機確認済み）

### 症状
- 依頼者の報告: HDR 表示をオフにしてページをたくさん移動したあと、オンにしても、待っても HDR の絵にならない（以前からある）。
- 旧方式の削除の確認のログ（16:35 の起動）で、HDR 表示をオンにした 4 回のうち 3 回（t=20166、27057、65761）は、`HDRVIEW: mode hidden reason=nonpresentable(BrushImageContentControl)` のまま、ページを移動するまで（2〜3.4 秒）子ウィンドウが出なかった。オフのあいだにページを移動しなかった 1 回（t=23414）は、0.5 秒で出た。
- 別の形: t=47016 に、オフのあいだに読み込んだページ（21）へ移ると、そのページの中身が SDR のまま読み込み済みとして扱われ、子ウィンドウが隠れて WPF の SDR の絵が約 170ms 出た（t=47257 に HDR に戻った）。

### 原因
1. HDR 表示では、選択中以外のコンテナを `KeepOnlyContainerVisible` で隠す。オフのあいだにページを移動すると、`UpdateFrameOpacity` が `ResetFade` で全部のコンテナを表示に戻す。オンにしたときの `PageFrameBox` の処理（`UpdateContainers(Heavy, ..., resetLayout: false)`）は `UpdateFrameOpacity` を通らないので、画面の外のコンテナも表示されたまま残る。子ウィンドウは表示されているコンテナの中身をすべて集める（`CollectScene` は `IsVisible` しか見ない）ので、画面の外のコンテナに残った SDR の中身（`BrushImageContentControl`）で隠れたままになる。次のページの移動で `KeepOnlyContainerVisible` が呼ばれるまで戻らない。
2. `PageFrameContainerCollection.SetDirty` は並んでいるコンテナにしか作り直しの印を付けず、使い回し用に取っておいたコンテナ（`_recycledContainers`、2026-11-28 の `c8e280e05` で追加）には付けない。同じページに使い回されると、`PageFrameContent.SetSource` が作り直し不要として抜け、オフのあいだに作った SDR の中身が読み込み済みのまま残る。ページの移動も読み込みを待たない。

### 変更
- `PageFrameBox`: HDR 表示を切り替えたとき、`UpdateContainers` のあとにコンテナの表示を合わせる（`UpdateContainerVisibilityForHdr`）。オンなら `KeepOnlyContainerVisible`、オフなら `ResetFade`（フェードの設定でも、選択中のコンテナをフェードインし直さないため）。ログ: `HDRDBG: Keep only selected container visible after HDR display was turned on.`
- `PageFrameContainerCollection.SetDirty`: 使い回し用のコンテナにも同じ印を付ける。使い回されたときに作り直され、読み込みが終わるまでは読み込み中になる。ログ: `HDRDBG: PageFrameContainerFactory.Update reuse content ... dirty=Heavy`（前は `dirty=Moderate`）。

### 確認してほしいこと
- HDR 表示をオフにしてページを何枚か移動し、オンにする。ページを移動しなくても、読み込みが終わったら HDR の絵になること。ログでは、オンにしたあと `mode visible` が出るまでにページの移動（`HDRPERF: ... move next=`）が無いこと。
- そのあと、オフのあいだに表示したページへ移る。SDR の絵が一瞬出ないこと。ログでは、移動のあとに `mode hidden reason=nonpresentable` が出ないこと。
- HDR 表示をオフにしたときに、表示が乱れないこと（とくにページの切り替えの設定がフェードのとき）。

### 実機確認（2026-12-15、18:00 の起動）
- 依頼者の評価: 上の 3 つとも問題なし。
- ログ: オフのあいだにページを読み込んだあと（2〜18 回）HDR 表示をオンにした 3 回とも、`Keep only selected container visible after HDR display was turned on.` が出て、ページを移動せずに 470〜540ms で `mode visible` になった。`mode hidden reason=nonpresentable` は 0 回。使い回しのコンテナが `dirty=Heavy` で作り直された回は 15 回。

## 作業中（2026-12-15）: 新方式を標準にして、旧方式を削除する（削除は実機確認済み）

### 経緯
- 依頼者の決定で、次の作業の 6 番目（新方式を標準にする）を、2.、3.、5. より先に行った。2. の HDR でないモニターでの扱いは、あとで決める。
- 6. のあと、依頼者の決定で 7. の旧方式の削除も続けて行った。

### 新方式を標準にする（実機確認済み）
- `HdrViewPresenter.IsSwitchOn` を `IsPresenterSelected` にし、`NEEVIEW_HDR_LEGACY_HOST=1`（AppContext: `NeeView.HdrLegacyHost`）が付いていなければ true にした。使っているのは `MainView` のコンストラクター（子ウィンドウを置くか）と `IsPresenterModeActive` の 2 か所だけで、ほかの分岐は変えていない。
- 前のスイッチ `NEEVIEW_HDR_VIEW_PRESENTER` は読まなくなった。付けたままでも害は無い。
- 旧方式のときは起動時に `HDRVIEW: legacy host selected by NEEVIEW_HDR_LEGACY_HOST` を出す。新方式のときは今までどおり `HDRVIEW: window build` が出る。

- 依頼者の確認: スイッチ無しで新方式、`NEEVIEW_HDR_LEGACY_HOST=1` で旧方式（ログに `legacy host selected` と `HdrSwapChainImageContentControl`）になった。
- `NEEVIEW_HDR_LEGACY_HOST` は、このあとの旧方式の削除で一緒に消した。

### 旧方式の削除（実機未確認）
- 削除したファイル: `HdrSwapChainHost.cs`、`HdrSwapChainImageContentControl.cs`。
- 新方式が借りていたものの移し先:
  - 共有の D3D11 デバイス（借りる、返す、前倒しの準備、起動時の確認からの引き継ぎ、持ち続けたデバイスを捨てる）は `HdrSharedDevice`（`NeeView/ViewContents/HdrSharedDevice.cs`、新規）。前倒しの準備（`Prewarm`）では、旧方式のシェーダーのコンパイルをやめ、デバイスだけ作る。新方式のシェーダーは今までどおり子ウィンドウを作るとき（`BuildWindowCore`）にコンパイルする。ログ: `HDRPERF: prewarm device=`（前は `device= shader= total=`）。
  - Ultra HDR の payload の登録と取り出し、キー作りは `UltraHdrPayloadStore`（`NeeView/Bitmap/UltraHdrPayloadStore.cs`、新規）。
  - スイッチの読み取りは `HdrSwitch.IsEnabled`（`NeeView/ViewContents/HdrSwitch.cs`、新規）。`HdrOutputProbe` の同じ関数もこれに置き換えた。
  - 子ウィンドウのウィンドウクラスと作成（クラス名は `NeeViewHdrViewPresenterWindow` に変えた）、親の `WS_CLIPCHILDREN` を外す処理、色空間の関数（`IsHdrOutputColorSpace`、`TryGetOutputDescription`、`ClearHdrMetadata`、`CreateHdr10Metadata`）、画素の変換（`CreateHalfBuffer`、`CreateBgra8Buffer`）は `HdrViewPresenter.cs` の中へ。`NormalizeSourceRect` は `HdrViewImageContentControl` の中へ。
- `ImageViewContentStrategy`: 旧方式の判定（`ShouldUseTrueHdrSwapChain` など）、切り替えの重ね合わせ（`HDRGEN`）、`NEEVIEW_HDR_DEBUG_FRONT_GREEN` を削除。HDR 表示で新方式の条件（`IsPresenterModeActive`）がそろえば `HdrViewImageContentControl`、そろわなければ WPF の表示（`BrushImageContentControl`）。前の中身を新しい中身に置き換えてから捨てる（`BeginInvoke`）のは残した。
- `ViewContent`: `ContainsHdrSwapChainContent` を削除。読み込み中は、今までの新方式と同じく前の画像を出したままにする。
- `BitmapPictureSource`: float の画像の先読み（`PrewarmSource`。旧方式だけが使っていた）を削除。
- 消したスイッチ: `NEEVIEW_HDR_LEGACY_HOST`、`NEEVIEW_HDR_DISABLE_SHADER_PATH`（シェーダーが無いと新方式は描けないので、`IsPresenterModeActive` の条件からも外した）、`NEEVIEW_HDR_DEBUG_FRONT_GREEN`、`NEEVIEW_HDR_DEBUG_OVERLAY`、`NEEVIEW_HDR_FRAME_DIAGNOSTICS`。残したスイッチ: `NEEVIEW_HDR_OUTPUT_PROBE`、`NEEVIEW_HDR_SKIP_HDR10_METADATA`、`NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN`、`NEEVIEW_HDR_KEEP_CHROME_SETTEXT`。
- ログ: 親の `WS_CLIPCHILDREN` を外したログが `HDRHOLD: parent WS_CLIPCHILDREN removed` から `HDRVIEW: parent WS_CLIPCHILDREN removed` に変わった。`HDRHOLD`、`HDRTRACE`、`HDRGEN`、`HDRVIS` は出なくなる。
- 残したもの: `PageFrameBox`、`PageFrameContainer`、`PageFrameContext` の HDR 表示中の分岐（フェードをやめてすぐ切り替える、選択中以外のコンテナを隠す `KeepOnlyContainerVisible`、読み込みが終わるまでページを移動しない `IsReadyToPageMove`、スクロールでの切り替え）。新方式もこの前提の上で確かめてきたため。旧方式のためだけのものがあるかは確かめていない。
### 旧方式の削除の実機確認（2026-12-15、16:35 の起動）
- 依頼者の評価: 挙動は問題なし。
- ログ: `window build ... device=True pipeline=True`、`prewarm device=` がオンのたびに出た。`HDRVIEW: parent WS_CLIPCHILDREN removed` は別ウィンドウの親でも出た。`HDRTEX: upload` 116 回はすべて `gain=3`、`upload-failed` は 0 回。旧方式のタグと `HdrSwapChain` は 0 回、例外も 0 回。
- `HDRWIN: visible-removed` は 57 回出たが、HDR 表示がオンのあいだは 0 回（起動中の 2 回と、オフのあいだの 55 回）。`HdrWindowTextGuard` はオンのときだけ動くので想定どおり。
- このログから、上の「HDR 表示をオンにしても HDR の絵が出ない不具合」を見つけた（以前からある不具合で、旧方式の削除とは関係ない）。

- 作業の途中で、削除した 2 つのファイルが git のインデックスに削除として載った（`git rm --cached` を使ったため）。元に戻す操作は依頼者に任せた。

### 確認してほしいこと（旧方式の削除）
- 今までの新方式と同じに動くこと。とくに、起動して最初の画像、ページ送り、HDR 表示のオフとオン、Ultra HDR と広色域の画像、表示エリアの別ウィンドウ化。
- ログ: `HDRVIEW: window build ... device=True pipeline=True`、`HDRPERF: prewarm device=`、`HDRVIEW: parent WS_CLIPCHILDREN removed`、`HDRTEX: upload ... gain=1|3`（Ultra HDR の payload が見つかっていること）。

## 作業中（2026-12-15）: 表示エリアの別ウィンドウ化への対応（新方式のみ、実機確認済み）

### 経緯
- 依頼者の決定で、次の作業の 1 番目（表示エリアの別ウィンドウ化、UI の名前は「メインビュー ウィンドウ」）から始めた。

### 調べたこと（WPF のソース、dotnet/wpf の main）
- `HwndHost.BuildOrReparentWindow`: `PresentationSource` が無くなると、子ウィンドウを壊さずに `SystemResources` の通知用の見えないウィンドウへ `SetParent` で預ける（`IsVisible` が false になるので `SW_HIDE` も来る）。新しい `HwndSource` に入ると、`SetParent` で親を付け替える。`BuildWindowCore` が呼ばれるのは、子ウィンドウのハンドルが 0 のときだけ。
- `Window` は `WM_CLOSE` の処理（`CloseWindowFromWmClose`）で `ClearRootVisual()` を呼び、ウィンドウを壊す前に中身を外す。そのため `MainViewWindow` を閉じても（コマンドでも閉じるボタンでも）、子ウィンドウは親ごと壊されず、先に預けられる。
- `HwndHost.WndProc` は `WM_NCDESTROY` で子ウィンドウのハンドルを 0 にする。何かの理由で子ウィンドウが親ごと壊されると、`DestroyWindowCore` を通らずに `BuildWindowCore` がもう一度呼ばれる。
- `MainViewWindow` は `AllowsTransparency` を使っていない（レイヤードウィンドウではない）ので、flip model のスワップチェーンは映るはず。
- 別ウィンドウにするとき（`MainViewManager.Floating`）は、メインウィンドウから外す、預ける、`MainViewWindow.Show()` で付け替える、の順。戻すとき（`Docking`）は、`MainViewWindow.Close()` で預ける、メインウィンドウに付け替える、の順。

### 変更
- `HdrViewPresenter`:
  - 親の付け替えを `PresentationSource.AddSourceChangedHandler`、`OnWindowPositionChanged`、`Evaluate` の始めの 3 か所で確かめる（`CheckParent`。`GetParent` が今の `HwndSource` と同じで、前の親と違うとき）。変わっていたら `PrepareParentWindow`（新しい親の `WS_CLIPCHILDREN` を外す、`HdrDisplayEnvironment.SetViewWindow`、`HdrOutputProbe.EnsureStarted`）を呼び、絵を出し直す（隠していなければ `_forcePresentTicks = 2`）。ログ: `HDRVIEW: window reparent parent= previous= reason= hidden=`。
  - WPF の木から外れているあいだ（`PresentationSource` が無いとき）は `Evaluate` で何もしない。外れていると表示中のページが 0 個に見え、`empty` で子ウィンドウを隠す処理に入る。そうなると WPF の画像を戻すので、新しいウィンドウで SDR の画像が先に出る。何もしないので、`IsCoveringImages` も付け替えのあいだ変わらない（新しいウィンドウで子ウィンドウが合成されるまでは、ページの背景の色が見える）。
  - （1 回目の確認で、下の「1 回目の確認を受けた変更」に置き換えた）付け替えたあと最初に描くときに、子ウィンドウのいるモニター（`MonitorFromWindow`）がスワップチェーンを作ったときと違えば、`ApplyColorSpace` で出力の色空間、SDR の白の明るさ、モニターの最大の明るさを決め直す（`RecheckOutput`）。スワップチェーンは作り直さない（捨ててから Present するまでのあいだ絵が無くなるため）。HDR10 の形式（R10G10B10A2）は SDR の出力にも、FP16 は scRGB にも使える。HDR でないモニターに移ったときは SDR で出力する（隠すかどうかは 2. で決める）。ログ: `HDRVIEW: output rechecked reason=reparent monitor= out=前->後 paperWhite= peak= headroom=`。
  - `BuildWindowCore` が 2 回目に呼ばれたとき（上の `WM_NCDESTROY` の場合）は、前のスワップチェーンと借りていたデバイスを先に返す。ログ: `HDRVIEW: window rebuild old= parent=`。ふだんは出ないはず。
- `HdrDisplayEnvironment`: HDR の状態（`TryGetMainWindowOutputAdvancedColor`）と SDR の白の明るさ（`TryGetSdrWhiteLevelNits`）を、表示エリアのあるウィンドウ（`SetViewWindow` で設定。無いか壊れていればメインウィンドウ）のモニターで調べる（`GetTargetWindowHandle`）。前は `TryGetMainWindowOutputAdvancedColor` が UI スレッド以外では例外になって `displayConfig` だけで決めていたが、覚えておいたハンドルを使うようになった。
- `HdrOutputProbe`: 記録する対象のウィンドウが変わったら、そのウィンドウのいるモニターを選び直して記録し直す。ログ: `HDROUT: target changed`、そのあと `start output=...`。
- 旧方式（`HdrSwapChainHost`）は触っていない。

### 心配な点、未確認
- 付け替えたあと、HwndHost が子ウィンドウを表示する（`SW_SHOW`）のと、こちらの Present の順は決まっていない。表示が先なら、1〜2 回の更新のあいだ、預ける前の絵（大きさが違う）が出る可能性がある。
- 別ウィンドウを出した直後の数フレームは、ページの背景の色が見える可能性がある（SDR の画像は出さない）。
- 別ウィンドウを開いたあと、ウィンドウを別のモニターへ動かしたときの追従は未対応（2. の作業）。
- DPI の違うモニターで別ウィンドウにしたときの位置と大きさは未確認。

### 1 回目の実機確認（2026-12-15）
- 依頼者の評価: 変な動きは無かった。
- ログ（2 回の起動）: 付け替えは 20 回以上、すべて `window reparent ... reason=source-changed`。`window rebuild` は 0 回（子ウィンドウは一度も壊されていない）。付け替えのたびに `HDROUT: target changed` と `start output=` が出た。
- 依頼者のモニターは 2 台。`DISPLAY1`（3840x2160、SDR の白は `level=1550`、124nits）と、縦置きの `DISPLAY2`（`desktop=(3840,-1041,2160x3840)`、`level=6000`、480nits）。どちらも HDR（`RgbFullG2084NoneP2020`、`maxNits=1030.0`）。
- 不具合 1: 別ウィンドウが `DISPLAY2` に出た 2 回とも、出力を決め直せていなかった。t=40045 は `output rechecked` が出ず、t=64950 は `output rechecked ... paperWhite=124.0`（`DISPLAY1` の値）だったのに、その 20ms 後の `HDROUT` は `DISPLAY2` を選んでいた。付け替えの直後の最初の描画では別ウィンドウはまだ `DISPLAY1` にいて、そのあと動いたと考えられる（`SourceInitialized` で位置を戻すのは付け替えより前なので、`Floating` の `Activate` か `AutoStretchWindow` で動いたと推測。未確認）。1 回だけの確かめが早すぎた。
- 不具合 2: `HDROUT` が `DISPLAY2` で `start` した直後に毎回 `error ... DXGI_ERROR_DEVICE_REMOVED` になり、500ms ごとにやり直していた。記録用に作った別のデバイスで、表示（共有のデバイス）には影響していない（そのあとも Present は続いていた）。回転させたモニターでは Desktop Duplication の絵が回転前の向き（横長）で届くのに、回転後の座標でコピーしていたため、範囲の外をコピーしたと考えられる。
- 不具合 3（今回の変更の前から）: 付け替えの直前、メインウィンドウの表示エリアが代わりの中身（空の画面）になった瞬間の `HDROUT` は `[4,4,4,4,4]`。表示エリアがメインウィンドウから出ていくので、これは期待どおり。

### 1 回目の確認を受けた変更（2026-12-15、実機未確認）
- `HdrViewPresenter`: 付け替えの直後に 1 回だけ確かめるのをやめ、描くたびに子ウィンドウのいるモニターを確かめる（`IsMonitorChanged`）。変わっていれば、絵の中身が同じでも描き直し、その前に `RecheckOutput` で決め直す。ウィンドウを動かしただけでは WPF のレイアウトが変わらず描き直しの要求が来ないので、親のウィンドウの `WM_WINDOWPOSCHANGED` をフックで受け、モニターが変わっていたら描き直しを求める（`RequestRender("monitor-changed")`）。別ウィンドウに限らず、ウィンドウを別のモニターへ動かしたときにも効く（2. の一部。Windows の HDR の切り替え、DPI、デバイスの消失、HDR でないモニターでの扱いは未対応のまま）。ログ: `HDRVIEW: output rechecked reason=monitor-changed|reparent|... monitor= out= paperWhite= peak= headroom=`。
- `HdrDisplayEnvironment.SetViewWindow` に渡すのを、親のウィンドウから子ウィンドウに変えた。DXGI がスワップチェーンの出力を決めるのも子ウィンドウの位置なので、2 台にまたがったときもそろう。
- `HdrOutputProbe`: 回転させたモニターでは、画面の座標を回転前の絵の座標に直す（`ToTexturePoint`。向きの対応は Microsoft のサンプルの考え方に合わせたもので、実機の絵と見比べていない）。コピーの前に 5 点が絵の中にあるか確かめ、外れていればその回は記録しない（ログ: `HDROUT: sample out of range texture= rotation=`、1 回だけ）。`start` のログに `rotation=` を足した。

### 2 回目の実機確認（2026-12-15）
- ログ: ウィンドウを 2 台のモニターのあいだでドラッグするたびに `output rechecked reason=monitor-changed` が出た（`DISPLAY2` に入ると `paperWhite=480.0 headroom=1.102`、`DISPLAY1` に戻ると `124.0`、`3.054`）。メインウィンドウでも別ウィンドウでも同じ。付け替え（別ウィンドウにする、戻す）も正常。`window rebuild` は 0 回。
- `DISPLAY1` 側の `HDROUT` に、ドラッグ中の黒（`[4,4,4,4,4]`）は無かった（ドラッグ中は測る位置も動くので、細かい明るさの比較はできない）。`DISPLAY1` に戻った瞬間の 1 回だけ、上の点が 570 前後で、次から 270 前後になる。決め直す前の `DISPLAY2` の白（480nits）で描いた絵が 1 回映ったと考えられる。2 台にまたがっているあいだは、ウィンドウの中央がないほうのモニターでは SDR の白が合わない（1 枚の絵なので、モニターごとに描き分けられない）。
- `HDROUT` は付け替えのときしかモニターを選び直さず、ドラッグで `DISPLAY2` へ動かしても `DISPLAY1` のままだった。そのため回転の対応は確かめられていない。

### 2 回目の確認を受けた変更（2026-12-15、実機未確認）
- `HdrOutputProbe`: 記録中に、対象のウィンドウの中央が今のモニターの外に出たら、そのモニターで記録し直す。ログ: `HDROUT: target moved to another output`、そのあと `start output= ... rotation=`。

### 3 回目の実機確認（2026-12-15）
- 依頼者の評価: `DISPLAY2` に置いたときの画像の白と、`DISPLAY2` の SDR の白（メニューなど）の明るさはそろっていた。ドラッグ中に気になるちらつきは無かった。
- ログ: ドラッグで `DISPLAY2` に入るたびに `target moved to another output` と `start output=\\.\DISPLAY2 ... rotation=Rotate270` が出た（縦置きは `Rotate270`）。`DEVICE_REMOVED` と `sample out of range` は 0 回。`DISPLAY2` で記録できた更新は 776 回、`DISPLAY1` は 854 回。
- 回転したモニターで、5 点の上下の順番が合っているかは確かめていない（式が違っていても点は絵の中に収まるため、このログでは区別できない）。値はドラッグに合わせて変わっているので、ウィンドウの付近を測っているとは考えられる。
- ウィンドウの中央がどのモニターにも無いあいだ（最小化と推測）、`output not found` が 500ms ごとに出る。記録用の処理だけの話なので、そのままにしている。
- 1. の作業（表示エリアの別ウィンドウ化）は、ここまでで完了とする。

## 作業中（2026-12-14）: 広色域とゲインマップの読み方の修正（新方式のみ、実機未確認）

### 経緯
- 依頼者の指摘: HDR 表示で、明るさだけ HDR で色域は SDR のまま（HDR 非対応のビュアーの絵にゲインを足しただけのよう）、全体に白浮きする。正は Camera Raw の現像画面で、Chrome は同等に見える。制作は P3、ときどき BT.2020。依頼者の決定で、次の作業の優先順位（上の 4.）より先に行った。
- 試料: リポジトリ直下の `test_p3.jpg`（Camera Raw の書き出し）。ベースは ICC v4 の `Display P3`（トーンカーブは sRGB と同じ形の `para`）。ゲインマップは RGB の 3 チャンネルで元画像と同じ 4065x3061。`hdrgm:GainMapMin` / `GainMapMax` / `Gamma` はチャンネルごとの `rdf:Seq`（要素の形）、`OffsetSDR` / `OffsetHDR`（1/64）と `HDRCapacityMin` / `Max`（0 / 2.3）は属性の形。ISO 21496-1 のメタデータも入っている（読んでいない）。

### 見つかった原因
- ベース画像を `BitmapCreateOptions.None` でデコードしていて、WPF が埋め込みのプロファイルで sRGB に変換していた（と考えられる。WPF の動きとしての理解で、手元では確かめていない）。sRGB の外の色はそこで切り落とされ、ゲインもその値に掛けていた。
- XMP を属性の形でしか読んでおらず、`test_p3.jpg` では `GainMapMin` が 0（本来 -1.07）、`GainMapMax` が 1.0（本来 2.6〜2.7）、`Gamma` が 1（本来 0.67〜0.71）になっていた。暗くするはずの場所が沈まず、明るい側も伸びないので、コントラストが縮んで白浮きに見える。
- ゲインマップを `Gray8` にしていて、チャンネルごとのゲインが失われていた。
- `Gamma` の戻し方が逆（`pow(g, gamma)`。仕様と libultrahdr は `pow(g, 1/gamma)`）。
- 表示の余裕（`HDRCapacityMin` / `Max`）を見ずに、ゲインを常に最後まで掛けていた。

### 変更
- `UltraHdrImageProcessor`: hdrgm の値を属性、要素、`rdf:Seq` の 3 通りで読み、チャンネルごとに持つ（`UltraHdrGpuPayload.GainMapMinRgb` など）。`HDRCapacityMin` / `Max` を読む。`OffsetSDR` / `OffsetHDR` の既定値を 1/64 にした。RGB のゲインマップは `Bgr32` のまま持つ。旧方式向けの double の値は赤のチャンネルの値。CPU の合成（旧方式）の `Gamma` の向きも直した。ログ: `HDR: UltraHdr metadata min=[...] max=[...] gamma=[...] ... capacity=...`。
- `HdrSourceColorProfile`（`NeeView/Bitmap/HdrSourceColorProfile.cs`、新規）: ICC の `rXYZ` / `gXYZ` / `bXYZ` と `rTRC` / `gTRC` / `bTRC`（`curv`、`para`）を読み、BT.2020 と BT.709 への行列（D50 から D65 へは Bradford。白が白に移るよう行ごとに合わせる）と、4096 段のトーンカーブの表を作る。P3 専用の近似は使っていない。行列の無い LUT だけのプロファイル、RGB 以外は対象外（今までどおり WPF の sRGB 変換）。sRGB とほぼ同じプロファイルも対象外。`test_p3.jpg` で、P3 から BT.2020 の行列が既知の値と一致することを確かめた（`artifacts/colorcheck` の確認用プログラム）。
- `BitmapPictureSource.TryCreateWideGamutBitmap`: HDR 表示が有効で、sRGB でない行列のプロファイルが付いた画像（WebP 以外）は、プロファイルで変換せずに 1 回だけデコードする（`DefaultBitmapDecoder.CreateWithoutColorConversion`。MagicScaler は通らない）。WPF に描く絵は、それを sRGB に変換する `ColorConvertedBitmap`（WPF が描くときまで変換しない）。画像エフェクトが有効なら `CachedBitmap` で先に変換する。変換していない画素とプロファイルは、WPF に描く絵に `ConditionalWeakTable` で結びつける（`HdrSourceColorProfile.Register` / `TryGet`）。ログ: `HDR: Wide gamut source ...`、`HDR: Wide gamut profile not used ... reason=...`。
- `HdrViewPresenter`:
  - テクスチャは変換していない画素から作り、トーンカーブの表（`R32G32B32A32_Float`、4096x1）も送る。16 ビットの画像は `R16G16B16A16_UNorm` で送る。RGB のゲインマップは BGRA で送る。ログ: `HDRTEX: upload ... gain=0|1|3`。
  - シェーダー: プロファイルのトーンカーブで線形に戻し、ベースの色空間のままゲインを掛け（チャンネルごと、`pow(g, 1/gamma)`、表示の余裕に合わせた重み）、行列で出力の色空間（HDR10 は BT.2020、scRGB と SDR は BT.709。scRGB は負の値で広い色を残す）に変える。プロファイルのある画像の透過は、出力の線形の値で背景と合成する。
  - ゲインの重み: 表示の余裕 = log2(モニターの最大の明るさ / SDR の白)。最大の明るさは `OutputDescription1.MaxLuminance`。重み = (余裕 - `HDRCapacityMin`) / (`HDRCapacityMax` - `HDRCapacityMin`) を 0〜1 に収めたもの。SDR の出力では 0。ログ: `HDRVIEW: output colorspace= ... maxNits= ...`、`swapchain created ... peak= headroom=`。
  - 子ウィンドウが画像を描いているあいだ（`IsCoveringImages`）、ページ側（`HdrViewImageContentControl`）は WPF に画像を描かない（`Rectangle.Fill` を透明にする）。依頼者の希望で、HDR 表示中は SDR の絵を先に出さず、変換も必要になるまでしない。子ウィンドウを表示してから 20ms 後に消し、隠すときは先に WPF の画像を戻して 20ms 後に子ウィンドウを隠す（`CoveringDelayMs`）。ログ: `HDRVIEW: covering on|off`。
- 旧方式（`HdrSwapChainHost`）のシェーダーは触っていない（チャンネルごとの値、`Gamma` の向き、広色域はどれも未対応のまま）。

### 心配な点、未確認
- 子ウィンドウが合成されない瞬間がまたあると、以前の「SDR の画像が透ける」ではなく、ページの背景の色が見える。
- 画像エフェクトの切り替えや、画像以外のページへの切り替えで、20ms の待ちが足りないと一瞬背景が見えるかもしれない。
- `ColorConvertedBitmap` の変換が WPF のデコード時の変換と同じ見た目になるかは未確認。
- 表示の余裕を超える明るさは、モニター側で頭打ちになる（なめらかに丸める処理は入れていない）。
- ICC の `cicp` タグ（PNG の cICP など）、ISO 21496-1 のメタデータ、`BaseRenditionIsHDR=True` は未対応（最後のものはログだけ出す）。
### 1 回目の実機確認（2026-12-14）
- 依頼者の評価: 見た目の違和感は消えた。
- ログ: `雑司が谷宣教師館` の画像はすべて `Display P3` として読め、ゲインマップは 3 チャンネル（`gain=3` が 219 回）。`maxNits=1030.0`、`headroom=2.343`。300ms 以上あけたページ送りは、ページ移動から Present まで中央値 3.9ms（前と同じ）。キーの連打では 30〜50ms 待つ。3 チャンネルのゲインマップでテクスチャの作成が約 22ms から約 36ms、1 枚 95MB に増えた。
- HDR 表示をオフにした瞬間に、画像の領域が 1 回だけ黒くなった（`HDROUT` で `[4,4,4,4,4]`、2 回とも）。WPF 用の絵を描くときに sRGB へ変換していて、20ms 待っても間に合わなかったと考えられる。下の変更で対応。
- Pixel 9 Pro XL の無編集の Ultra HDR（`19.jpg`、`test_p3_original_pixel.jpg`）は、ベースが本物の sRGB（`sRGB IEC61966-2.1`）で、ゲインマップは 1 チャンネル、4 分の 1 の大きさ。`Gamma` は省略、オフセットは 0。ほかに `Depth` と `Confidence` のマップと、中身が公開されていない `GCamera:HdrPlusMakernote` がある。ISO 21496-1 は無い。広い色の情報はもともと入っていない。`test_p3.jpg` の P3 と 3 チャンネルのゲインマップは Camera Raw が作ったもの。
- `test_p3.jpg` の XMP の目次（`Item:Length=98450`）は、元の Pixel のファイルのゲインマップの長さのまま（Camera Raw が引き継いでいる）。今までは長さが合わないので最後の JPEG を使い、たまたま正しかった。

### 1 回目の確認を受けた変更（2026-12-14、実機未確認）
- 子ウィンドウを隠すとき（`SetHidden`）は、表示中のページの WPF 用の絵を作業用のスレッドで先に作り（`HdrViewImageContentControl.PrepareWpfImageAsync`。`ColorConvertedBitmap` を `CachedBitmap` にする）、できてから WPF の画像を戻し、60ms（`HideDelayMs`）後に子ウィンドウを隠す。待っているあいだは子ウィンドウが前の絵を出したまま。ログ: `HDRVIEW: hide wpf-ready items= prepare=`、`window hidden reason= elapsed=`。
- ゲインマップの JPEG は、2 つ目以降で自分の XMP に `hdrgm:GainMapMax` を持つものを選ぶ。無ければ目次の長さ、それも無ければ最後の JPEG。hdrgm の値はゲインマップの JPEG の XMP から読む（無いときだけファイル全体）。ログ: `HDR: UltraHdr gain-map jpeg foundBy=xmp|directory-length|last ... metadata=gain-map|file`。
- SDR の白の明るさ（上の 4. の 4 番目）: HDR 表示中は、メインウィンドウのいるモニターの Windows の「SDR コンテンツの明るさ」（`DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL`。1000 が 80nits）を `PaperWhiteNits` にする。読めなければ 203nits。SDR の画像、ゲインマップのベース、背景の白のすべてに使う（依頼者は計画を任せると言っていた。Chrome も同じ考え方のはずだが未確認）。モニターは `GetMonitorInfo` の名前と、表示経路のソースの GDI 名で突き合わせる。UI スレッド以外からはメインウィンドウに触れないので、UI スレッドで読めたハンドルを覚えておく。ログ: プロファイルの `detail` の `sdrWhite=(\\.\DISPLAYn level= nits=)`、`HDRVIEW: swapchain created ... paperWhite=`。
- 心配な点: Windows の設定を起動中に変えても、スワップチェーンを作り直すまで（HDR 表示のオフとオンなど）反映されない。

### 2 回目の実機確認（2026-12-14）
- 依頼者の評価: どれも良好。SDR の明るさは Windows の設定どおりで、設定を変えたあと HDR 表示のオフとオンで追従した。`test_p3.jpg` は Camera Raw と同等（前回はハイライトが NeeView のほうがやや強かったが、今回は同じ）。
- ログ: 依頼者の「SDR コンテンツの明るさ」は普段 128nits（`level=1600`）。
- HDR 表示のオフで黒が出るのは、高速で画像を切り替えた直後だけ（依頼者は直さなくてもよいと言っている）。ログでは、オフにしたとき `hide wpf-ready items=0` で、表示中の `HdrViewImageContentControl` が 0 個（HDR 表示のオフでページの中身が作り直される）。ふだんは 60ms のうちに WPF の新しい中身が出るが、切り替えの直後はデコードが混んでいて間に合わず、背景（`[5,5,5,5,5]`）が 100〜130ms 見えたと考えられる。直すなら、`inactive` のときは WPF 側のページが読み込み済みになるまで（上限つきで）子ウィンドウを隠さずに待つ。
- ゲインマップの探し方が、`雑司が谷宣教師館\SDR\` の画像（Camera Raw で SDR として書き出したもの）で `foundBy=last` になっていた。元の Pixel のファイルの `hdrgm:Version` と目次だけが残っていて、ゲインマップは無い。最後の JPEG（14〜37KB。縮小版のプレビューと思われる）をゲインマップとして使い、既定値（`GainMapMax=1`、最大 2 倍）で SDR の画像の明るいところを持ち上げていた。今回の変更の前からあった動き。下の変更で対応。

### 2 回目の確認を受けた変更（2026-12-14、実機未確認）
- ゲインマップは「自分の XMP に `hdrgm:GainMapMax` を持つ JPEG」か「目次の長さと同じ長さの JPEG（主画像を除く）」だけにした。どちらも無ければゲインマップは無いものとして SDR で表示する。ログ: `HDR: UltraHdr gain-map jpeg not found (treated as SDR)`。

- 上の「高速で切り替えた直後」の見立ての補足: ログを見直すと、デコードし直しは HDR 表示をオフにした直後に始まっていて、順番待ちはしていなかった。時間を食っているのはデコードし直しそのもの（100ms 以上）。高速で切り替えた直後に起きやすいのは、先読みのデコードと CPU を取り合うためと推測（未確認）。依頼者から「切り替えられた過去の画像の読み込みをキャンセルする」案が出たが、黒が短くなる程度で消えはしない見込みと伝え、下の方法にした。

### 3 回目の変更（2026-12-14、実機未確認、依頼者の了承済み）
- 子ウィンドウを隠すとき（`HideAfterWpfImageReadyAsync`）、まず表示中のページの読み込みが終わるまで待つ（`CollectScene` の `pending` が 0 になるまで。10ms ごと、上限 1000ms の `HideWaitLimitMs`）。そのあと WPF 用の絵を用意し、WPF の画像を戻して 60ms 後に隠す。待っているあいだは子ウィンドウの HDR の絵が出たまま。ログ: `HDRVIEW: hide wpf-ready items= load= prepare=`、`hide wait limit pending=[...]`。
- ゲインマップを元の大きさのままデコードする（`DecodeGainMap` で元の画像の大きさに広げるのをやめた）。Pixel の写真（ゲインマップが 4 分の 1）で、CPU と GPU のそれぞれで 1 枚あたり約 12MB 減る。GPU は画像の中の位置で読むので大きさに依らない。旧方式のシェーダーも同じ。CPU の合成（`CreateScRgbBitmap`）は大きさが違えば広げる。縦横比が元の画像と違うときはログを出す（`HDR: UltraHdr gain-map aspect differs ...`。EXIF の回転がゲインマップにそろっていない可能性。以前から未対応）。

### 4 回目の実機確認と、末尾のページの削除で落ちる不具合（2026-12-15）
- 依頼者の評価: HDR 表示のオフでの黒は出なくなった。ゲインマップの大きさの変更も見た目の問題なし。ログでは、オフにしたとき 7 回とも読み込みを待ってから入れ替え（`load=` の中央値 200ms、上限に届いた回は 0）、オフの直後の暗い絵は 0 回。Pixel の写真のゲインマップは `1004x756` などのまま読めていて、テクスチャは 1 枚 60MB から 48MB、作成は 14〜20ms。
- 依頼者が見つけた不具合: HDR 表示がオンのとき、フォルダーの最後の画像を表示したまま NeeView で削除すると、落ちることがある（HDR 表示がオフなら落ちない。落ちたときはファイルは消えていない）。削除に成功したときも一瞬黒が出ることがある。
- 原因（イベントビューアーの .NET Runtime の記録から）: Debug ビルドの `Debug.Assert(node?.Value.Content is PageFrameContent)`（`SelectedContainer.Set`）が `FailFast` で止めていた（そのため `ErrorLog` は書かれない）。HDR 表示では `KeepOnlyContainerVisible` が選択中以外のコンテナを `IsHitTestVisible = false` にしている。末尾のページを削除すると、`MoveToCore` の `FillContainersWhenAligned` から `RemoveOutRangeContainers` が選択中（削除したページ）のコンテナを消し、`SelectedContainer.SetAuto` から `PageFrameBox.SelectTargetNode` が呼ばれる。`GetViewContainer` は操作できるページのコンテナしか候補にしないので見つからず、`CollectNode().First()` に落ち、それがページでないコンテナ（`DummyPageFrameContent`）のときに止まる。先頭がたまたまページのコンテナなら落ちない。
- 一瞬の黒: 削除したページの表示を先に止める（`DisposeViewContent`）ので、表示中のページはあるのに描ける画像が無い状態で、子ウィンドウが背景だけの絵を出していた（`HDRVIEW: present ... items=[]`）。

### 4 回目の確認を受けた変更（2026-12-15、実機未確認）
- `PageFrameBox.SelectTargetNode`: `GetViewContainer` で見つからなければ、操作できない状態でもページのコンテナ（`CollectNode<PageFrameContent>().FirstOrDefault()`）を選ぶ。このあと `MoveToCore` が移動先を選び直すので、仮の選択でよい。
- `HdrViewPresenter.Evaluate`: 表示中の画像のページはあるのに描ける画像が 1 つも無いときは Present せず、前の絵を出したままにする。ログ: `HDRVIEW: hold ... pending=[no-geometry:...]`。

### 残り
- 3 チャンネルのゲインマップは 1 画素 4 バイト（BGRA）で持っている。GPU に 8 ビット 3 チャンネルの形式が無いので、そのままにしている。

## 作業中（2026-12-12）: 表示エリア全体を覆う 1 つの子ウィンドウへの置き換え（一部実機確認済み）

### 経緯
- ページごとの子ウィンドウを出し入れする方式では、DWM がウィンドウの表示・非表示・重なり順の変化と、スワップチェーンの絵を同じ更新にそろえられず、どの絵も映らない更新（黒）が挟まることを `HDROUT` で確認した（下の「調査中（2026-12-07）」の節）。前のコンテナを隠しただけでも、新しい子ウィンドウの合成を確認してから前を隠しても起きた。
- 依頼者の決定: 表示エリア全体を 1 つの子ウィンドウで覆い、ページ送りでは同じスワップチェーンに Present するだけにする。表示エリアに重なる NeeView 自身の部品（自動で隠れるメニュー、ページのスライダー、フィルムストリップ、自動で隠れるサイドパネル、ページのタイトル、NeeView 内の通知など）が隠れるのは許容。HDR でない画像も同じ子ウィンドウで描く。画像エフェクトが有効なときは子ウィンドウを隠して全部 WPF で描く（SDR へのエフェクトはいまどおり）。HDR のままのエフェクトはあとで検討する。
- 計画: `~/.claude/plans/elegant-swimming-wind.md`（段階 0〜7）。段階 0（共有部分の移動）は、旧方式と比べられるよう後回しにした。旧方式を消す段階 7 で移す。

### 今回の実装（段階 1〜2 と、段階 3 の最小限）
- スイッチ `NEEVIEW_HDR_VIEW_PRESENTER=1`（AppContext: `NeeView.HdrViewPresenter`）のときだけ新方式。付けなければ旧方式のまま。（2026-12-15 に新方式を標準にし、旧方式を削除した。このスイッチはもう無い。）
- `HdrViewPresenter`（`NeeView/ViewContents/HdrViewPresenter.cs`）: `MainView` の `View` グリッドに 1 つだけ置く HwndHost。子ウィンドウ、スワップチェーン（FlipDiscard、HDR10 の R10G10B10A2、だめなら FP16 の scRGB）、シェーダー、テクスチャの置き場所（`HdrViewTextureCache`。2026-12-14 の先読みで最大 10 枚、768MB に変更）を持つ。
  - 描き直しの要求（表示エリアのレイアウト、祖先の RenderTransform の変化、設定の変更など）を受けると、`CompositionTarget.Rendering` で、変化が止まるまで毎フレーム確かめる。
  - `SocketView` の下の表示中の `ViewContent` を集め、次のように決める。
    - 画像（`HdrViewImageContentControl`）だけなら、背景色で塗ってから画像を描き、Present する。前回と同じ内容なら Present しない。画像の組が変わったときは `Present(1)`、位置だけのときは `Present(0)`。
    - 読み込み中のページがあれば、Present せず前の絵を出しておく（`HDRVIEW: hold`）。
    - 画像以外のページ、エフェクトが有効、表示中のページが無い、HDR 表示がオフのときは、子ウィンドウを隠す（`HDRVIEW: mode hidden reason=...`）。戻すときは、隠したまま Present してから表示し、2 フレーム Present し直す。
  - テクスチャは UI スレッドで、必要になったときに作る（2026-12-14 の先読みで、作業用のスレッドで作る形に変更）。
- `HdrViewImageContentControl`（`NeeView/ViewContents/HdrViewImageContentControl.cs`）: ページ側の場所取り。画像、payload のキー、切り出し範囲と、子ウィンドウから見た画像の 3 隅と切り抜きの範囲（デバイスピクセル）を渡す。子ウィンドウを隠したときに備えて、WPF にも同じ画像を描いている（子ウィンドウの下に隠れる）。
- シェーダー: 画像の外は `discard`（見開きの 2 枚を同じ絵に描くため）。SDR の 8 ビット画像も sRGB から線形に直す。scRGB の出力でゲインマップと SDR の白の明るさを反映する（旧方式のシェーダーはどちらも抜けていた）。透過のある画像は表示エリアの背景色と合成する（ページの背景の設定はまだ反映しない）。
- 背景: `PageFrameBackground.Bg1Brush` が単色ならその色、そうでなければ黒。SDR の白の明るさ（203nits 固定）で塗る。
- `HdrSwapChainHost` には、共有のデバイスを借りる `TryAcquireSharedDevice` / `ReleaseSharedDeviceReference`、子ウィンドウを作る `CreatePresenterChildWindow`、いくつかの関数を internal にしただけの変更。
- ログ: `HDRVIEW: window build|destroy`、`swapchain created|resized`、`present gen= reason= items=[id:ページ:種類:大きさ] out= size= texture= render= present=`、`hold`、`mode hidden|visible`、`HDRTEX: upload|evict`、`HDRPERF: view-present`。

### 実機確認（2026-12-12、`NEEVIEW_HDR_VIEW_PRESENTER=1`）
- 依頼者の評価: 肉眼ではかなり安定。横長と縦長の切り替えの違和感も減った。ただし「前→黒→前→次」が 3 回（2→3 は薄く暗くなる程度、10→11、26→27）。
- `HDROUT` では、真っ黒（`[4,4,4,4,4]`）は 0 回。3 回とも、ページ移動（`HDRPERF move`）の 2.6〜3.1ms 後の 1 回の更新だけ、前の画像が暗くなり（→11 なら `[456,27,12,7,1]` が `[82,13,8,4,1]`）、次の更新で元に戻った。そのあいだ子ウィンドウには何もしていない（Present も表示の変更も無い）。
- 暗くなった値は、前の画像を WPF で SDR 表示した明るさに近い。子ウィンドウがその 1 回だけ合成されず、下の WPF の絵（場所取りが描いている SDR の画像）が見えたと考えられる。旧方式の 4nits の黒も、同じことが起きて下の WPF の背景が見えていたと考えられる。
- 原因の見立て: ページ移動のたびにウィンドウのタイトル（画像名）が変わる。WPF の `WindowChrome`（`WindowChromeWorker._HandleSetTextOrIcon`）は、`WM_SETTEXT` と `WM_SETICON` のたびに `WS_VISIBLE` を外して `DefWindowProc` に渡し、付け直す（標準のタイトルバーを描かせないため）。その一瞬に DWM が合成すると、親が見えない扱いになった子ウィンドウのスワップチェーンだけが抜ける、と推測。タイトルバーや画像の外の背景が暗くならなかったこととも合う。
- 4→5、22→23 の「次が暗く出てから安定」は、`HDROUT` では新しい画像の明るさが最初の更新から一定。モニターのローカルディミングの反応と考えられる。

### タイトルの変更への対策（2026-12-12、実機未確認）
- `HdrWindowTextGuard`（`NeeView/ViewContents/HdrWindowTextGuard.cs`）を `MainWindow` と `MainViewWindow` に付けた。`Loaded` で `HwndSource` にフックを付け、`WindowChrome` より先に `WM_SETTEXT` / `WM_SETICON` を受け取る（フックはあとから付けたものが先に呼ばれる前提。違っていればログで分かる）。
- `WS_VISIBLE` は外さず、`WS_CAPTION` の一部（`WS_DLGFRAME`）を一瞬外して `DefWindowProc` に渡す。`DefWindowProc` は `WS_CAPTION` のときだけタイトルバーを描き直す。
- HDR 表示がオンのときだけ動く。`NEEVIEW_HDR_KEEP_CHROME_SETTEXT=1`（AppContext: `NeeView.HdrKeepChromeSetText`）で無効にして `WindowChrome` に任せる。
- ログ: `HDRWIN: attached ...`、`settext handled ...`、`visible-removed ...`（誰かが `WS_VISIBLE` を外そうとした。これが出ていれば、`WindowChrome` に先を越されているか、ほかの処理が外している）。
- 旧方式（ページごとの子ウィンドウ）にも効くはず。
- 心配な点: 一瞬 `WS_DLGFRAME` を外すことで、タイトルバーの周りや枠がちらつく可能性。

### タイトルの変更への対策の実機確認（2026-12-12、新方式と併用）
- 依頼者の評価: 「前→黒→前→次」は皆無。
- ログ: ページ送り 27 回のタイトルの変更は、27 回とも `HDRWIN: settext handled`。`visible-removed` は起動中（`MainWindow.Show` の途中、画像を出す前）の 2 回だけで、ページ送りのあいだは 0 回。`HDROUT` でも、ページ移動から Present までのあいだに暗い更新は 0 回。
- 残った「次が暗く出てから安定」（2→3、19→20、22→23、縦長から横長の 26→27 で前の領域だけ暗い）は、どれも `HDROUT` で新しい画像の明るさが最初の更新から一定。26→27 も、記録している中央の縦の線は前の縦長の画像の領域に入っていて、そこが一定。モニター側（ローカルディミング）の反応と考えられる。
- 起動中の 2 回の `visible-removed` を、こちらのフックが処理しなかった理由は未確認（HDR 表示の設定を読み込む前だった可能性）。画像を出す前なので見た目への影響は無い。

### テクスチャの先読み（段階 4、2026-12-14、実機未確認）
- 先読みの前は、ページ移動から Present まで毎回 20〜25ms（ほぼテクスチャの作成時間）かかっていた。
- `HdrViewTextureCache` を作り直した。
  - テクスチャは作業用のスレッド 1 本で作る（`ID3D11Device.CreateTexture2D` は別のスレッドから呼べる。描画とスワップチェーンの操作は UI スレッドのまま）。UI スレッドでは作らない。
  - 画像のデコードが終わった時点（`ImageViewSourceStrategy.LoadCoreAsync` の最後）で `HdrViewPresenter.RequestPrefetch` を呼び、先に作り始める。Ultra HDR の payload のキーは `ArchiveEntry` から作って渡す（画像のオブジェクトで payload が見つからないとき、ゲインマップ無しで作ってしまわないように）。
  - ページ側の `HdrViewImageContentControl` を作ったときにも、表示用として頼む（先読みより先に作る）。
  - 描くときにテクスチャがまだできていなければ、Present せず前の絵を出したまま待つ（`HDRVIEW: hold ... pending=[texture:...]`）。できたら描き直す。
  - 画像は弱い参照で持ち、使われなくなった画像のテクスチャは捨てる。上限は 10 枚、768MB。捨てるのは UI スレッドだけ（描画の途中で捨てないため）。表示中の絵が使っているものは捨てない。
  - 凍結されていない画像（ほかのスレッドから読めない）は作れないので、子ウィンドウを隠す（`upload-failed`）。
- ログ: `HDRTEX: upload source=prefetch|demand label= kind= size= bytes= elapsed= sinceRequest=`、`evict reason=dead|lru`、`skip not-frozen`。
- 実機確認（2026-12-14）: 依頼者の評価は「速くなった気がする」。ページ移動から Present までは、先読みの前の 22〜26ms から、ほとんどが 3〜7ms になった（`texture=0.0`）。テクスチャ 73 回のうち先読み 67 回、表示の直前 6 回、失敗 0 回。すべて `kind=2`（Ultra HDR）。20〜54ms かかった回は、速い連打や離れたページへの移動で、デコードそのものが終わっていなかった回。ページ送りのあいだの暗い更新は 0 回。HDR 表示のオフとオンの切り替え（`mode hidden reason=inactive`、作り直し）も正常に戻った。
- 心配な点: 作業用のスレッドがテクスチャを作っている途中で子ウィンドウが壊れると、共有のデバイスが先に捨てられる可能性がある（ふだんは前倒しの準備で作ったデバイスを持ち続けるので、捨てられるのは HDR 表示をオフにしたときだけ）。

### 未対応（次の段階）
- 市松模様の背景、ページの背景の設定、Windows の「SDR コンテンツの明るさ」。
- 表示エリアを別ウィンドウにしたとき（`MainViewWindow`）の親の付け替え。`WS_CLIPCHILDREN` を外す処理と `HdrOutputProbe` が新しい親に向かない。
- モニターの移動、Windows の HDR の切り替え、デバイスの消失。
- パノラマ表示（複数のコンテナが見えるとき）は未確認。


## 関連ドキュメント
- 実装開始前の初期条件、ログ運用、再現手順、最初の着手順: [HANDOVER_BOOTSTRAP.md](HANDOVER_BOOTSTRAP.md)

## 調査中（2026-12-07）: 切り替え時にたまに出る黒い画面

### 症状
- HDR→HDR の切り替えで、たまに一瞬黒い画面が挟まる。毎回ではない。
- 切り替えの前に出ることもある。スロー撮影では「A、黒、A、B」の順に見えた（A: 2026-11-21 16.15.13.jpg、B: 2026-11-21 16.15.15.jpg）。

### いまのログで分かったこと
- 黒が出た回も出なかった回も、`HDRHOLD:` と `HDRPERF:` の並びはほぼ同じで、区別できない。
- 前の子ウィンドウのコンテナが隠れた時点（`visible-changed visible=False`）では `held=False` のままで、`HDRHOLD: begin` は新しい子ウィンドウが表示されたあと（`reason=empty-rect`）に出ている。あいだは約 55ms。このあいだ前の子ウィンドウが実際に見えていたかは、ログに出ていなかった。

### 仮説（未確認）
- 新しい子ウィンドウは `WS_VISIBLE` 付きで作られ、重なり順のいちばん上に来る。最初の Present の直前に `ApplyWindowRect` で全面の大きさになるので、DWM がその絵を合成する前のフレームでは、中身の無いウィンドウが前の画像の上に黒く見えるかもしれない。
- HwndHost が遅れて送る隠す要求（`SWP_HIDEWINDOW`）が、新しいコントロールがまだ Hidden のうちに届くと、`stale hide ignored` にならずに本当に隠れる。そのあと表示の要求で戻ると「黒、A、B」の順になりうる。

### 追加したログ（`HDRTRACE:`、`HdrSwapChainHost.cs`「切り替えの観測ログ」）
- `HDRPERF:` と同じ時計（`t=`）を使う。`Summarize-HdrPerf.ps1` の集計には入らない。`Extract-HdrTimeline.ps1` の抽出対象には追加した。
- `trace-start trigger=visible-false|build-window|hold-begin:*`: 記録の始まり。そこから 90 フレーム、子ウィンドウの状態を記録する（状態が変わったフレームだけ）。
- `frame=N onScreen=K [ctrl=... wv= r= ui= shown= held= presented=] ...`: 子ウィンドウを重なり順（上から）に並べる。`r` は実際の位置と大きさ（`GetWindowRect`）。`onScreen=0` のフレームは、どの子ウィンドウも出ていない。
- `poschanging ... flags= decision=stale-ignored|kept-held|hold-begun|hidden|show`: 子ウィンドウに届いた表示と非表示の要求と、その扱い。`hidden` は実際に隠れたもの。
- `poschanged ... windowVisible=`: 表示と非表示が実際に変わったとき。
- `hold-refused reason= ...`: 残す処理を断った理由（一度でも絵を出した子ウィンドウのみ）。
- `apply-rect`、`present`: 記録中に、子ウィンドウを動かしたときと Present したとき。
- 記録のあいだは `CompositionTarget.Rendering` を購読するので、WPF は毎フレーム描画する。そのせいで症状の出かたが変わる可能性がある。

### `HDRTRACE` で分かったこと（2026-12-08、160Hz のモニター）
- 上の仮説の 2 つ目（隠す要求で本当に隠れる）は外れ。隠す要求はすべて `stale-ignored` か `kept-held` で、`onScreen=0` のフレームも無かった。
- 「表示された」（`shown`）の判定は `Present` を呼び終わった直後で、その 0.3〜0.5ms 後に新しい子ウィンドウを重なり順のいちばん上に上げ、5〜24ms 後に前の子ウィンドウを隠していた。`Present` は DWM に絵を渡すだけで、画面に出るのは次以降の書き換えなので、まだ中身の出ていない新しい子ウィンドウが上に乗って黒く見えたと考えられる（8→9 で「9 の領域が黒くなってから 9 が出た」と一致）。
- 待ちを WPF の描画のフレーム数（2 フレーム）で数えていたが、160Hz では 1 フレームが約 6ms で、処理が重なると 2〜4ms おきに来ることもある。画面の書き換えを待てていなかった。
- 黒が出た回と出なかった回で、隠すまでの時間に明確な差は無かった。`Present` が画面の書き換えに間に合ったかどうかで分かれていると推測（書き換えのタイミングは記録していない）。
- 9→10 の「重なった部分だけ暗い」と、13→14 の「明るさの乱高下」の原因は分かっていない。

### 修正（2026-12-08、実機未確認）
- 新しい子ウィンドウの絵が画面に出たのを DXGI のフレーム統計（`GetFrameStatistics` の `PresentCount` と、`Present` 直後の `LastPresentCount`）で確かめてから、前の子ウィンドウを隠す。確かめられないときは `Present` から 50ms（`HoldOnScreenFallbackMs`）、確かめられるときでも 150ms（`HoldOnScreenLimitMs`）で打ち切る。
- 新しい子ウィンドウを上に上げるのをやめた。代わりに、残す子ウィンドウをいちばん上に置き、新しい子ウィンドウは作った時点でいちばん下に置く。
- 待ち時間はすべてミリ秒にした。`no-pending` は 34ms、上限（`timeout`）は 600ms。以前の 4 フレームと 90 フレームは、160Hz で約 25ms と約 560ms だった。
- ログ: `HDRHOLD: next on screen ... stats|limit|fallback ...`、`HDRPERF: ... on-screen ...`、`HDRTRACE: ... wait-on-screen ...`、`present ... id=`。`hold-release` に `elapsed=` を追加。
- 確認の目安: `next on screen` が `stats` で終わっているか（`fallback` や `incomparable` ばかりなら、フレーム統計が使えていない）。`release reason=timeout` は 0 件が正常。
- 副作用: 切り替えが、画面の書き換え 1〜2 回分ほど遅く見える可能性がある。

### 修正後の実機確認（2026-12-11）
- 症状は残った。依頼者の観察（スロー撮影）:
  - 「前→黒→前→次」が 9→10、18→19、20→21、26→27 で出た。
  - 切り替え直後に次の画像が暗い、または明るいまま少しして安定する、が多数（15→16、19→20、22→23、24→25、25→26 など）。
  - 9→10 では 9 の領域だけ暗かった。26→27 では、26 の領域が「黒」を経てから何も無い状態へ、時間をかけてフェードした。27 も何も無い状態からフェードインした。
  - 17→18 では、黒と 18 が同時に半分ずつ重なったような見た目になった。
  - 縦長の画像からの切り替えで、次の画像が暗く見えることが多い（依頼者の印象）。
- ログ:
  - フレーム統計は使えた。最初の数フレームは `hr=0x887A000B`（`DXGI_ERROR_FRAME_STATISTICS_DISJOINT`）で、そのあと `stats` で 10〜40ms で確認できた。
  - 27 回中 6 回（2、5、9、14、21、25 枚目）は `limit displayed=0`（150ms 待っても新しい絵が画面に出たと記録されない）。重なり順と大きさは `stats` の回と同じで、違いは分かっていない。
  - 黒が出た回も、Win32 のウィンドウの状態（表示状態、位置、重なり順）は期待どおりだった。前の子ウィンドウはずっと表示状態で、いちばん上にあった。
- 見立て（いずれも未確認）:
  - 時間をかけたフェードは DWM の動きではなく、モニターのローカルディミング（区画ごとのバックライト調光）によるものと推測。`minNits=0.0200` から、OLED ではなくバックライトのある液晶と推測。縦長の画像のあいだ左右の区画のバックライトが落ちていて、次の横長の画像で左右がゆっくり明るくなる、と考えると「縦長からの切り替えで暗い」と合う。9→10 の「9 の領域だけ暗い」はこれだけでは説明できない。
  - 「前→黒→前」は実際に黒いフレームが出ていると推測。MPO（GPU の別の層で重ねる表示）と DWM の合成のあいだで、前の子ウィンドウの出し方が切り替わった瞬間ではないかと考えている。
- 追加したログ: `HDRTRACE: frame=...` の、画面に出ている子ウィンドウに `cm=<出し方>/<画面に出た最後の絵の番号>` を付けた（`IDXGISwapChainMedia.FrameStatisticsMedia` の `CompositionMode`）。`Composed` は DWM の合成、`Overlay` は MPO。

### 2 回目の実機確認（2026-12-11、モニターは INNOCN GA32V1M、ローカルディミングを「中」から「低」に）
- GA32V1M は HDR 有効時にローカルディミングを完全にはオフにできない。
- 依頼者の分類（多い順ではなく、目立つ順）:
  - A: 前→黒→前（明るい）→前（普通）→次（明るい）→次（安定）。4→5 の 1 回。最優先。
  - B: 次が安定したあと、前の領域が黒を経て何も無い状態へフェードし、暗く見える。26→27。
  - C: 前が消えるのと次が出るのが同時に起き、暗く見える。17→18。
  - D: 次が暗く出てから安定する。多数。目立たない。
  - E: 次が明るく出てから安定する。21→22、24→25、25→26。目立たない。
  - F: 次が出たあと、前が消えるまで 120ms ほどかかる。9→10。見た目は問題ない。
- 「前→黒→前」は、ローカルディミングを「低」にしてから 1 回（A）まで減った（前回は 4 回）。
- `cm=` は `Composed` と `None` だけで、`Overlay` は 1 回も出なかった。MPO の仮説は外れ。
- A の 4→5 では、前の子ウィンドウはずっと `Composed` で、新しい子ウィンドウは下にあり、`stats` で 30ms 後に確認してから隠していた。ログ上は黒くなる理由が見当たらない。前の子ウィンドウは残しているあいだ Present していないので、「前（明るい）→前（普通）」の明るさの変化はモニター側の反応と推測。
- `limit` の回（27 回中 8 回）は、新しい子ウィンドウの `cm=` が最後まで `None/0` のままだった。前の子ウィンドウを隠して新しい子ウィンドウだけになっても `None/0`。それでも依頼者には新しい画像が見えていた（F の 9→10）。最初の Present がフレーム統計に載らないことがあり、画像 1 枚につき Present は 1 回なので番号が進まず、上限の 150ms まで待っていた。C の 17→18 も `limit` の回で、横長の 17 が縦長の 18 を全部覆ったまま 150ms 待ち、17 を隠した瞬間に 18 が見えたと考えられる。

### 2 回目の確認を受けた変更（2026-12-11、実機未確認）
- 新しい絵が画面に出たと記録されないまま 50ms（`HoldRepresentAfterMs`）過ぎたら、同じ絵をもう一度 Present する（1 枚につき 1 回だけ）。ログ: `HDRHOLD: re-present for statistics ...`。
- 調査用のスイッチ `NEEVIEW_HDR_SKIP_HDR10_METADATA=1`（AppContext: `NeeView.HdrSkipHdr10Metadata`）。スワップチェーンに HDR10 のメタデータを設定しない。ログ: `HDR: HDR10 metadata skipped by NEEVIEW_HDR_SKIP_HDR10_METADATA.`。

### A（前→黒→前）のスロー撮影の観察（2026-12-11、240fps 相当、1 コマ約 4.2ms）
- 黒くなるのは画像の領域だけ。タイトルバー、タスクバー、画像の外の背景（グレー）は暗くならない。
- 4→5 のコマ送り: A → 上から黒 → 全面が黒 → 下が黒 → 下が薄く黒 → A（12 コマ）→ B が上から出始める。黒は 4 コマ（約 17ms）。書き換えは上から下に進む（160Hz で 1 回約 6.25ms）ので、PC から黒い絵が届いていたのは書き換え 1〜2 回分と推測。
- 黒が出始めてから B が出始めるまで 16 コマ（約 67ms）。ログでは A を隠したのが t=23525.0 なので、黒が出始めたのは t=23458〜23465 ごろ。ページ移動（`move` 23458.0）、前のコンテナが隠れた時点（`visible-changed` 23459.6）、新しい子ウィンドウの作成（23465.5）と重なる。スワップチェーンの作成（23490 ごろ）より前。
- この間、A の子ウィンドウには Present も、位置や大きさの変更も、隠す要求も記録されていない。アプリが A に何もしていないのに、A の領域が黒く合成されたと考えられる。

### 画面に送られた絵の記録（`HdrOutputProbe.cs`、2026-12-11、実機未確認）
- 調査用のスイッチ `NEEVIEW_HDR_OUTPUT_PROBE=1`（AppContext: `NeeView.HdrOutputProbe`）。最初の子ウィンドウを作ったときに、別のスレッドで Desktop Duplication を始める。
- DWM が画面を更新するたびに、メインウィンドウのクライアント領域の中央の縦の線上の 5 点（上から 10%、30%、50%、70%、90%）の明るさ（nits）を読み、前に記録した値から変わったときだけ記録する。
- ログ: `HDROUT: t=... frame present=<DWM がその絵を出した時刻> accumulated=... x=... nits=[...]`。`present=` は `t=` と同じ時計。`start ...`、`acquire failed ...`、`error ...` も出る。
- 黒い絵が送られていれば、画像の領域なのに nits がほぼ 0 の行が出るはず。出なければ、黒はモニター側で起きている。
- Desktop Duplication を動かすと、DWM の動きが少し変わる可能性がある。

### 3 回目の実機確認（2026-12-11、`Log-1.0.0 a.txt` と `Log-1.0.0 b.txt`）
- 実験 2（`b.txt`、`NEEVIEW_HDR_SKIP_HDR10_METADATA=1`）は無効。スイッチの実装が `SetHDRMetaData(HdrMetadataType.None, in default(HdrMetadataHdr10))` を呼んでいて、これが `E_INVALIDARG` で失敗し、同じ `try` の中の色空間の設定ごと失敗扱いになった。HDR の子ウィンドウが一度も準備できず、代わりの表示になっていた。scRGB の経路（`TryApplyScRgbColorSpace`）にも以前から同じ呼び方があり、同じ理由で必ず失敗していたはず（HDR10 が使えるあいだは通らない）。
- 実験 1（`a.txt`、`NEEVIEW_HDR_OUTPUT_PROBE=1`）で、黒い絵が PC から送られていることを確認した。
  - 8→9（依頼者の A、黒 4 コマ、前 3 コマ、次）: `HDROUT` が `present=51611.0 nits=[4,4,4,4,4]`、`51617.1` で前の画像の値（`[190,255,381,38,31]`）に戻り、`51642.3` で次の画像。黒は DWM の更新 1 回分。5 点とも 4nits で、前の画像と無関係。前の子ウィンドウが合成されず、下の WPF の暗い部分が見えたと推測。
  - 黒の直前 6ms のあいだの出来事: 新しい子ウィンドウを全面の大きさにする（51605.2）、その Present（51605.9）、前の子ウィンドウをいちばん上に置き直す（51606.8）、隠れている古い子ウィンドウの破棄（`DestroyWindowCore` 51607.8）、HwndHost から前の子ウィンドウへの隠す要求 3 回（`kept-held` 51608.4〜51608.6）、新しい子ウィンドウの表示要求。
  - `kept-held` は隠すフラグを外すだけのつもりだったが、`WndProc` が位置と大きさを上書きして `SWP_NOCOPYBITS`（中身を捨てる）を足していたので、実際には「同じ位置に中身を捨てて置き直す」になっていた。
  - 13→14（依頼者の G、47 コマ変わらず、黒 3 コマ、次）: `limit` の回。前の子ウィンドウを隠した直後（56409.7）に `nits=[4,4,4,4,4]`（56411.1）、次の更新（56417.2）で次の画像。新しい子ウィンドウが、前を隠した時点でまだ合成されていなかった。
  - `limit` の回で同じ絵をもう一度 Present しても、6 回とも 2 回目も記録されなかった。待つ時間を 2 回目の Present から数え直していたので、合計 210ms 以上待っていた（依頼者の F、44 コマ変わらず）。
  - 17→18（依頼者の D、裏の 18 が一瞬かなり暗い）: 前を隠したあとの `HDROUT` は 1 行だけで、その後 5% 以上の変化は無い。PC から送った絵の明るさは一定なので、暗く見えたのはモニター側（ローカルディミング）と考えられる。8→9 で黒のあと前の画像に戻ったときの値も黒の前と同じで、以前の「黒のあと前が明るい」もモニター側の反応と考えられる。

### 3 回目の確認を受けた変更（2026-12-11、実機未確認）
- `SetHDRMetaData(HdrMetadataType.None, 0, IntPtr.Zero)` でメタデータを外すようにした（`ClearHdrMetadata`）。失敗しても色空間の設定は失敗扱いにしない。
- `WndProc` の `WM_WINDOWPOSCHANGING` で、位置と大きさが今と同じなら `SWP_NOMOVE | SWP_NOSIZE` にして、`SWP_NOCOPYBITS` を足さない。
- 前の子ウィンドウを残すとき、すでにいちばん上なら重なり順を触らない。
- 切り替えの途中（前の子ウィンドウを残している、次の子ウィンドウの絵を待っている、絵を出す前の子ウィンドウがある）に破棄される、隠れた子ウィンドウは、スワップチェーンの解放とウィンドウの破棄を後回しにする。150ms ごとに確かめ、切り替えが終わっていたらまとめて壊す。ログ: `HDRTRACE: ... destroy-deferred ...`、`destroy-finished ...`。
- 同じ絵をもう一度 Present する処理（`TryRepresentForStatistics`）は効かなかったので削除した。フレーム統計で確認できないときの上限は、Present から 60ms（`HoldOnScreenLimitMs`）にした。
- 上の 3 つ（`SWP_NOCOPYBITS`、重なり順、破棄の後回し）は、8→9 の黒の直前に起きていた操作のうち、前の子ウィンドウか DWM のウィンドウの並びに触るもの。どれが原因かは切り分けていない。
- G（`limit` の回で前を隠した直後の黒）は、この変更では直らない見込み。新しい子ウィンドウが前の子ウィンドウに全部覆われていると、DWM がそれを合成しない（`cm=None/0`）ことがあり、前を隠してから合成されるまで 1 回分の更新があく。根本的には、ページごとに子ウィンドウを作り直さず、1 つの子ウィンドウに次の画像を Present する形にすれば、ウィンドウの表示、非表示、重なり順の変更そのものが無くなる。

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

## 備考
- 品質優先モードでは、未準備フレームを無理に見せないことを最優先とする。
- 進行保証は表示更新ではなく、最新世代追従と状態可観測性で担保する。