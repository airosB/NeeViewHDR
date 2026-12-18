# HANDOVER

## 次のエージェントへの指示（2026-12-17、コピー用）

以下をそのまま次のエージェントに渡す。

1. 最初に読む
   - この HANDOVER の全体。終わった作業の経過は消してあり、いまの仕組みとその理由、既知の制限だけが残っている。
   - 終わった作業の経過（実機確認のログ、試して効かなかったこと）は、コミット `c28950b98` の版の HANDOVER.md と HANDOVER_BOOTSTRAP.md にある。削除した旧方式（ページごとの子ウィンドウ `HdrSwapChainHost`）のコードは、コミット `aa6bfe2fa` 以前にある。黒い画面の仕組みを調べ直すとき以外は読まなくてよい。
2. 現在の状態
   - HDR 表示は、表示エリア全体を覆う 1 つの子ウィンドウ `HdrViewPresenter` だけで描く（下の「いまの仕組み」）。
   - 実機で確認済み: ページ送りの黒と暗転の解消、先読みによるページ移動から Present まで 3〜7ms、広色域とゲインマップ、Windows の「SDR コンテンツの明るさ」への追従、表示エリアの別ウィンドウ化、モニターの移動、Windows の HDR の切り替え、DPI の変化、HDR でないモニターでの SDR の出力。
   - VRAM の削減（2026-12-18）: HDR 表示で画像を送り続けると、プロセスの VRAM（専用）が 1〜2.4GB で揺れていたのを、800〜1000MB に収めた。あわせて先読みのテクスチャが当たるようになり、ページ移動から Present まで中央値 29ms → 3ms（120ms ごとのページ送り、R2R 版）。仕組みは下の「テクスチャ」。依頼者が実機で、見た目が変わらないこと、VRAM が低いまま一定なこと、ページ送りが速く安定したことを確認済み。
   - 起動の高速化（2026-12-17）: R2R 版で、起動から `StartupLog.Finish` まで 1684ms → 1093ms（作業前のコミット `c6fe59bf4` の版と交互に 15 回ずつ起動した中央値）。依頼者が体感と表示を確認済み。仕組みは下の「起動の高速化」。
   - HDR 表示の作業は、すべてコミット `0e9743751` までに入っている。コミットは依頼者が行うので、エージェントはコミットしない。git のインデックスも触らない。
3. 守ること
   - ページ送りで、子ウィンドウの表示・非表示、重なり順、位置を変えない。画面の切り替えは、同じスワップチェーンへの Present 1 回で行う。
   - 次のページのテクスチャがそろうまで Present しない（前の絵を出したままにする）。準備のできていない絵や、SDR を先に出してから HDR にする表示はしない。watchdog などで表示を強制しない。
   - 親ウィンドウの `WS_VISIBLE` を外す処理を入れない。`HdrWindowTextGuard` を外さない。
   - 待ち時間はフレーム数ではなくミリ秒で決める。依頼者のモニターは 160Hz。
   - UI スレッドでテクスチャを作らない。テクスチャを捨てるのは UI スレッドだけにする（描画の途中で捨てないため）。
   - シェーダーのソースには ASCII 以外の文字を入れない（日本語のコメントがあるとコンパイラに渡る長さがずれ、`X3000: unexpected end of file` で失敗する）。
   - コードのコメントは自然な日本語にする（依頼者の CLAUDE.md の方針）。
   - 起動中に GPU のデバイスを作る処理（`StartupRenderWarmUp`、`TrueHdrPresentationProbe`）を同時に走らせない。UI スレッドで GPU のデバイスを作ったり、シェーダーをコンパイルしたりしない（下の「起動の高速化」）。
   - 起動時間は R2R 版で測る。Debug や R2R 無しの Release は JIT の分が大きく出て、削るべき場所を見誤る。
   - 依頼者のモニター（INNOCN GA32V1M、mini-LED。HDR 表示中はローカルディミングを完全には切れない）では、「次の画像が暗く出てから安定する」見え方がある。`HDROUT` で PC の出力の明るさが最初から一定なら、モニター側の反応として追わない。
4. 次の作業（依頼者に優先順位を確認してから始める。決まらなければ上から）
   1. 背景の実機確認。2026-12-16 に、市松模様、カスタム（画像）の背景、透過画像の下のページの背景（`PageBackgroundSource`）を子ウィンドウで描くようにした（下の「背景」）。ビルドとシェーダーのコンパイル（`fxc`）までは確かめたが、実機ではまだ見ていない。確かめること: 背景の種類ごと（黒、白、自動、チェック、チェック（暗）、カスタムの単色、カスタムの画像のタイル・Fill・Uniform・UniformToFill）に、HDR 表示のオンとオフで見え方がそろうか。透過画像の下のページの背景（単色、格子模様）がズームや回転に付いてくるか。表示エリアの別ウィンドウ化、DPI の変化、スライダーなどを自動で隠さないとき（表示エリアの余白、`MainViewMargin`）に、模様の位置がずれないか。
   2. 片付け（残り）。`PageFrameContainer` の切り替え用の差し替え先 `_transitionContentControl`（新しい中身を不透明度 0 で重ねておき、読み込みの 120ms 後に入れ替える）は、旧方式のときにこのフォークで足したもので、upstream には無い。HDR 表示では使っていない（`AttachContent` と `EndContentTransition` の HDR の分岐）。SDR でも要らなければ、差し替え先ごと外して upstream と同じ入れ替え方に戻せる。外すなら、HDR 表示のオフでページ送り（フェードあり・なし）、パノラマ、ブックの切り替えを実機で確かめる。
      - 2026-12-16 に済んだもの: CPU の合成（`UltraHdrImageProcessor.TryCreateHdrBitmap` と、それだけが使うキャッシュ、`BitmapPictureSource` の `_cachedHdrBitmap` など）、`Extract-HdrTimeline.ps1` の出なくなったタグ、`PageFrameContainer.FadeIn` / `FadeOut` の HDR の分岐（HDR 表示では呼ばれないため）。`SetStable` と `AttachContent` / `EndContentTransition` の HDR の分岐は今の仕組みでも要るので残し、理由を下の「ページの表示まわりの HDR の分岐」に書いた。
   3. 起動の高速化の続き。残りの重い区間（R2R 版、2026-12-17）は、`App ctor` まで（ランタイムの起動）と `App.xaml` で約 230ms、`MainWindow` の XAML で約 100ms（`MenuBarView.InitializeComponent` 30ms、`AddressBarView.InitializeComponent` 45ms）、`Show begin` から `OnSourceInitialized enter` まで約 120ms（最初のレイアウト）、`Show end` から `ContentRendered` まで約 30〜40ms（描画の待ち）。どれも WPF の部品を作る処理なので、見えていない部品をあとで作るような画面の作りの変更になる。どこまで変えてよいか依頼者に確かめてから始める。
      - `App.xaml` は ResourceDictionary ごとに測った（合計 60ms、`NVStyles` 14ms、`NVTheme` 19ms、`Generic` 15ms ほか）。飛び抜けて重いものは無い。
      - 設定の JSON の型情報の準備（`UserSettingTools.WarmUpDeserializer`、別スレッドで約 150ms）は、`System.Text.Json` のソース生成（`JsonSerializerContext`）にすればさらに縮むはず。設定ファイルの読み書きの仕組みが変わるので、依頼者にまだ相談していない。
5. ビルド
   - WSL から `dotnet.exe build NeeView/NeeView.csproj -c Debug -p:Platform=x64 -p:BuildProjectReferences=false -nologo -v minimal`。依存も含めたビルドは、SevenZip が `netstandard2.0` のエラーを出すことがある（`dotnet.exe build NeeView.sln -c Debug -p:Platform=x64` なら通る）。
   - 起動時間を測る R2R 版（配布と同じ設定）: `dotnet.exe publish NeeView/NeeView.csproj -p:PublishProfile=FolderProfile-x64.pubxml -c Release -o 'D:\Node\NeeViewHDR\artifacts\r2r-startup'`。`Profile` フォルダーは publish で消えないので、設定は残る。
   - 起動時間の計測（WSL から。どれも `artifacts/` の下で、git には入らない）
     - `artifacts/startup-bench.ps1`: 起動し、ログに `StartupLog.Finish` が出たら 3 秒待って `CloseMainWindow` で閉じる、を指定の回数くり返す。
     - `artifacts/bench-tools/run.sh <名前> <回数>`: publish してから続けて起動し、ログを `Profile/bench/Log-<名前>.txt` へ移す。ログは追記式なので、計測ごとに移す。
     - `artifacts/bench-tools/ab.sh <名前> <回数>`: `artifacts/r2r-startup-a` と `artifacts/r2r-startup` を 1 回ずつ交互に起動する。依頼者の PC はほかのアプリで CPU の使用率が揺れ、続けて測ると ±100ms 以上ぶれるので、差が小さいときはこちらで 15 回ずつ測り、中央値で比べる。
     - `artifacts/bench-tools/agg.py <ログ> 1`: 1 回目（キャッシュが冷えている）を除いた区間ごとの中央値。`cmp.py <ログA> <ログB>`: 2 つのログで 12ms 以上違う区間。
     - `artifacts/baseline-src`: 作業前のコミット `c6fe59bf4` のソース。比べるときのビルド元。
   - VRAM の計測（2026-12-18、`artifacts/vram-tools/`）: `run.sh <名前> none [-Scenario basic|fast|book] [-Steps n] [-IntervalMs n]` で、`artifacts/r2r-vram` の版を試料のフォルダーで起動し、キー操作でページを送りながら、プロセスと GPU 全体の VRAM（パフォーマンスカウンター）を記録する（`EXE_DIR=r2r-startup` で別の版）。ログは `Profile/bench/Log-<名前>.txt`。`lat.sh <ログ>` でページ移動から Present までの時間と `source=demand` の数。GUI を操作するので、依頼者が PC を使っていないときに行う。
6. 実機確認
   - 手元では HDR の画面を見られないので、確認は依頼者に頼む。起動の仕方（実行ファイルのフォルダーで PowerShell から）:
     ```powershell
     $env:NEEVIEW_HDR_OUTPUT_PROBE = "1"
     .\NeeViewHDR.exe
     ```
   - ログは `NeeView/bin/x64/Debug/net10.0-windows/win-x64/Profile/Log-1.0.0.txt`。起動ごとに上書きされることも、前回の分に続けて書かれることもある。依頼者が別名で保存していることもある。
   - 依頼者はデータを取るのに時間がかかる。1 回の確認でなるべく多く判断できるよう、必要なログやスイッチを先に入れてから頼む。見てほしいことは具体的に書く。
7. ログの見方
   - `HDROUT: ... frame present=<DWM が出した時刻> nits=[...]`: DWM が送った絵の、ウィンドウ中央の縦の線上の 5 点（上から 10%、30%、50%、70%、90%）の明るさ。変わったときだけ出る。ページ移動（`HDRPERF: ... move next=`）から `HDRVIEW: present` までに、値が下がった行が無いこと。黒なら 4 前後（NeeView の背景）、前の画像の SDR 版が見えたなら元の値の 2〜5 割になる。
   - `HDRVIEW: present gen= reason= items=[...] out= size= bg= texture= render= present= hr=`（`bg=` は表示エリアの背景の上の層の種類、`HdrViewBackgroundKind`）、`background image failed`、`hold ... pending=[...]`、`mode hidden|visible reason=`、`window hidden`、`covering on|off`、`hide wpf-ready`。
   - `HDRVIEW: swapchain created|resized`、`output colorspace= ... state=(...) hdr= mismatch=`、`output rechecked reason= out=前->後 paperWhite=前->後`、`display message`、`display state changed`、`window reparent`、`device lost`、`device recreated`。
   - `HDRTEX: upload source=prefetch|demand page= ...`、`upload failed ... deviceLost=`、`evict reason=dead|far page= current=`、`defer label= page= current=`（先読みを後回しにした）。`page=-1` はページが分からない（閉じたブックなど）。先読みが効いていれば、ページ送りで `source=demand` は出ない（Home や End などで先読みの外へ飛んだときだけ出る）。
   - `HDRMEM: upload|release textures= texBytes= local= nonLocal= budget= gcHeap=`: テクスチャの数と合計、このプロセスが GPU で使っている量（DXGI の `QueryVideoMemoryInfo`。`local` がタスクマネージャーの専用 GPU メモリに当たる）。数が変わったか量が 8MB 以上変わったときだけ出る。2026-12-18 の時点では、`local` は `texBytes` より 400〜500MB 多い（スワップチェーン 3840x2105 の 2 枚で約 65MB、残りは WPF の描画やドライバーの分と思われるが、内訳は確かめていない）。増えていく分ではない。
   - `HDRWIN: settext handled`。ページ送りのあいだに `visible-removed` が出たら、タイトルの対策が効いていない。
   - `HDR: UltraHdr metadata ...`、`HDR: UltraHdr gain-map jpeg foundBy=...`、`HDR: Wide gamut source ...`（画像の読み込み）。
   - `tools/HdrDiag/Extract-HdrTimeline.ps1` で上のタグの行を抜き出せる。
   - `[Startup] <時刻>ms (+<差分>ms) <ラベル> [jit= gc= pause= alloc= cpu= pcpu=] t=<スレッド>`: 起動時間の計測（`StartupLog`、Release でも出る）。時刻はプロセスの開始から。`(span <時間>ms)` は区間の長さで、差分の基準を動かさない。`jit` `gc` `pause` `alloc` `pcpu` はプロセス全体の累計、`cpu` はその行を出したスレッドの CPU 時間（15ms 単位）。差分が大きいのに `cpu` が増えていなければ、そのスレッドは待っていた。`pcpu` だけ増えていれば、ほかのスレッドを待っていた。ログファイルの準備前の行はためておき、`App.Startup: TraceListener ready` の前にまとめて出す。
   - `[Startup] ... (span ...) Dispatcher[depth=] priority= op=`: 起動中に UI スレッドで 8ms 以上かかった Dispatcher の処理（`StartupDispatcherProbe`）。入れ子の内側の時間は外側にも含まれる。

## いまの仕組み（要点と理由）

### 1 つの子ウィンドウで描く（`HdrViewPresenter`）
- `MainView` の `View` グリッドに 1 つだけ置く HwndHost。スワップチェーン（FlipDiscard、`Scaling.None`）、シェーダー、テクスチャの置き場所を持つ。
- 理由: ページごとに子ウィンドウを出し入れしていた旧方式では、DWM がウィンドウの表示・非表示・重なり順の変化と、スワップチェーンの絵を同じ更新にそろえられず、どの絵も映らない更新（黒）が挟まった（`HDROUT` で確認）。
- 表示中の `ViewContent` を集め（`CollectScene`。`IsVisible` しか見ない）、画像（`HdrViewImageContentControl`）だけなら背景を塗ってから画像を描く。読み込み中のページやテクスチャ待ちがあれば Present せず前の絵を残す（`hold`）。画像以外のページ、画像エフェクトが有効、表示中のページが無い、HDR 表示がオフのときは子ウィンドウを隠して WPF で描く。
- 子ウィンドウは `CreateWindowEx` の素の Win32 ウィンドウ（`HwndSource` にすると WPF の描画面が同じウィンドウにでき、大きくズームしたときに描画スレッドが落ちた）。`WS_DISABLED` と `HTTRANSPARENT` でマウスを親に通す。ズーム・パン・回転はシェーダーで描く（画像の 3 隅から位置の対応を求める）。
- 子ウィンドウは WPF の絵より必ず上に合成されるので、表示エリアに重なる NeeView 自身の部品は子ウィンドウの下に隠れる。次の部品には `HdrViewOverlay.IsEnabled` の印を付け、見えているあいだその四角を子ウィンドウの形から切り抜く（`HdrViewPresenter.UpdateOverlayRegion`、`SetWindowRgn`。ログは `HDRVIEW: region holes=[...]`、角丸は `r<ピクセル>`）。切り抜きはレイアウトが変わるたびと `HdrViewOverlay.Invalidate` で確かめ、変わったときだけ付け直す。ページ送りでは変わらない。
  - 自動で隠れるメニュー、スライダー、フィルムストリップ（`MainWindow` の `LayerMenuSocket`、`LayerPageSliderSocket`、`LayerFilmStripSocket`）と、別ウィンドウ化した表示エリアの自動で隠れるタイトルバー（`MainViewWindow` の `CaptionBar`）。2026-12-16 に実機で確認済み。
  - 自動で隠れるサイドパネル（`SidePanelFrameView` の `LeftIconGrid`、`LeftPanel`、右も同じ）、通知（`NormalInfoMessageView` の `InfoTextArea`、`TinyInfoMessageView` の `TinyInfoTextBlock`）、ページのタイトル（`MainWindow` の `PageCaption`）。2026-12-16 に実機で確認済み（パネルの幅を変えると切り抜きも追いかける。通知が消え終わると切り抜きが外れる）。通知とページのタイトルは角丸で切り抜く（`HdrViewOverlay.CornerRadius`）。
  - 部品自身か先祖の不透明度が 0 なら切り抜かない。通知はフェード（`AutoFadeTriggerAction`）で見えなくなったあとも、文字が消されるまで表示のまま残るため。不透明度の変化ではレイアウトが変わらないので、`AutoFadeTriggerAction` がフェードの始めと終わりに `HdrViewOverlay.Invalidate` を呼ぶ。フェードの途中は切り抜いたまま。
  - 部品の後ろには画像は出ず、表示エリアの背景が見える（子ウィンドウが覆っているあいだ、ページ側は WPF に画像を描かないため）。通知とページのタイトルは背景が半透明（`Notification.Background` が `#88000000`）なので、SDR のときと違って画像が透けない。スライダーやパネルの不透明度を下げたときも同じ。
  - 表示エリアの中の部品（`MainView` の、ページが無いときのメッセージ、ルーペの倍率表示 `LoupeInfo`、スライドショーのタイマー `SlideShowTimer`、読み込み中のマーク、処理中の `ProgressRing`）、小さい「読み込み中」の表示（`Generic.xaml` の `PART_NowLoadingTiny`）、トースト（`ToastCard` の `Root`）、処理中の表示（`ProgressBox` の中央の枠）、名前の変更の入力欄（`RenameManager.Add` で印を付ける）。2026-12-16 に実機で確認済み。
    - スライドショーのタイマーは、中の棒の `Width` が毎フレーム変わるので、棒ではなくタイマー全体（高さ 4 の帯）を切り抜く。棒の伸びていないところは背景が見える。
    - 「読み込み中」の表示は、`PART_NowLoading` が不透明度 0 近くで `Hidden` になる作りなので、フェードの出始めと消え終わりでレイアウトが変わり、`Invalidate` なしで切り抜きが付く。大きい表示（`PART_NowLoadingNormal`、表示エリア全体を `Window.Background` で塗る）は、HDR 表示では今までどおり出さない（`NowLoadingView.DisplayNowLoading`。読み込みのあいだ前の画像を出したままにする作りと合わないため）。小さい表示（`Tiny`、`TinyIconOnly`）は HDR 表示でも出す。`TinyIconOnly` は背景が透明なので、輪の周りの四角に背景が見える。
    - トーストは右から滑り込む（`RenderTransform` のアニメーション）。切り抜きは滑り込む前のレイアウトで最後の位置に付くので、滑り込むあいだは背景の四角の中にトーストが入ってくる見え方になる。終わったときに `HdrViewOverlay.Invalidate` を呼ぶ（`ToastCard` のコンストラクター）。
  - 対象外: `MainView` の `ActiveMarker`（動画の再生のときだけ使い、中の四角が `Hidden` のままで画面に出ない）。サイドパネルの境目の `GridSplitter`（背景が透明なので、切り抜くと画像に細い穴が開く）。ポップアップ（メニュー、ツールチップ、右クリックのメニュー）は別のウィンドウなので、もともと子ウィンドウの上に出る。
- 子ウィンドウが画像を描いているあいだ（`IsCoveringImages`）、ページ側は WPF に画像を描かない。表示してから 20ms 後に消す。隠すときは、表示中のページの読み込みを待ち（上限 1000ms）、WPF 用の絵を作業用のスレッドで先に作り、WPF の画像を戻して 60ms 後に子ウィンドウを隠す。そのあいだは子ウィンドウが前の絵を出したまま。
- 親ウィンドウの `WS_CLIPCHILDREN` を外す（`NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN=1` で外さない）。付いたままだと子ウィンドウの下が描き直されず、隠した瞬間に古い絵が見える。
- `HdrWindowTextGuard`（`MainWindow` と `MainViewWindow`）: WPF の `WindowChrome` は `WM_SETTEXT` / `WM_SETICON` のたびに親の `WS_VISIBLE` を一瞬外すので、ページ移動でタイトルが変わるたびに子ウィンドウが 1 回分合成されず、下の WPF の絵が見えた。こちらで先に受け取り、`WS_DLGFRAME` を一瞬外して `DefWindowProc` に渡す。HDR 表示がオンのときだけ動く（`NEEVIEW_HDR_KEEP_CHROME_SETTEXT=1` で無効）。
- 表示エリアの別ウィンドウ化（`MainViewWindow`）では、HwndHost が子ウィンドウを壊さずに親を付け替える。`CheckParent` で気づき、新しい親の準備（`WS_CLIPCHILDREN`、`HdrDisplayEnvironment.SetViewWindow`、`HdrOutputProbe`）をして絵を出し直す。WPF の木から外れているあいだは何もしない。

### テクスチャ（`HdrViewTextureCache`）
- 作業用のスレッド 1 本で作る。画像のデコードが終わった時点（`ImageViewSourceStrategy.LoadCoreAsync`）で先読みを頼み、ページ側を作ったときに表示用として頼む（先読みより先）。上限は 10 枚、768MB。画像は弱い参照で持つ。凍結されていない画像は作れないので、子ウィンドウを隠す（`upload-failed`）。
- 上限を超えたら、表示中のページから遠いページのものから捨てる（`evict reason=far`）。ページは `PageContent` を弱い参照で持ち、番号は使うときに読む（並べ替えで変わるため）。ほかのブックのページと、ページの分からないもの（サムネイルなど）は最も遠い扱い。
  - 理由: 以前は使った時期の古い順に捨てていた。先読みは表示中のページに近い順に届くので、古い順に捨てると次に見るページから捨ててしまう。依頼者の設定（先読みのページ数 `PreLoadSize` が 15）では、先読みしたテクスチャが表示の前にすべて捨てられ、ページ送りのたびに表示用として作り直していた（`upload source=demand` が毎回出ていた）。
  - 上限に達しているときに、残っているどれよりも遠いページの先読みが届いたら、作らずに後回しにする（`defer`）。遠いから捨てたものも、画像が生きているあいだは後回しの印を付けて残す。表示中のページが変わったら（`SetCurrentPages`、`Pin` の直後に呼ぶ）、後回しにしたものを近い順に、上限に入る分だけ作り直す。
- テクスチャを捨てたら、描画のパイプラインから画像を外して `Flush` する（`TrimTextures`、0.1ms ほど）。D3D11 は Release されたテクスチャのメモリを、GPU が使い終わったかを確かめてから返す（遅延破棄）。確かめるのは命令を GPU に送るときなので、ページ送りでしか描かないこの子ウィンドウでは、捨てた分が 1GB 以上たまり、ときどきまとめて返っていた（依頼者が見た「Home と End で VRAM が 1GB と 2GB に分かれる」はこのため。方向に意味は無く、どのタイミングでまとめて返ったかの違い）。
  - `IDXGIDevice3.Trim` も足すと 50〜90MB ほど減るが、UI スレッドで中央値 2.4ms・最大 15ms かかり、テクスチャを作るのも遅くなる（17ms から 22ms）ので入れていない。
- 作業用のスレッドは、デバイスの参照を 1 つ増やして使う（UI スレッドがデバイスを捨てても使い続けられるように）。
- 表示中の絵のテクスチャ（`Pin`）と、次の絵に使う画像のテクスチャ（`Reserve`）は捨てない。上限を超えても、この 2 組は残す（パノラマで多くのページが見えているとき、作っては捨てるのをくり返して絵が止まったため）。
- 子ウィンドウと重ならないページは、待つ対象にも描く対象にもしない（`CollectScene` の `IsInView`）。

### 色とゲインマップ
- sRGB でない行列のプロファイル（ICC の `rXYZ` など、`curv` / `para` のトーンカーブ）が付いた画像は、WPF の変換を通さずにデコードし（`BitmapPictureSource.TryCreateWideGamutBitmap`、`HdrSourceColorProfile`）、GPU でトーンカーブと行列をかける。WPF に描く絵は `ColorConvertedBitmap`。WebP、LUT だけのプロファイル、RGB 以外、sRGB とほぼ同じプロファイルは対象外。
- Ultra HDR: hdrgm の値を属性、要素、`rdf:Seq` の 3 通りで読み、チャンネルごとに持つ。ゲインマップは「自分の XMP に `hdrgm:GainMapMax` を持つ JPEG」か「目次の長さと同じ長さの JPEG」だけ（Camera Raw が SDR で書き出した画像に、元の目次と縮小版のプレビューが残っていることがあるため）。無ければ SDR。ゲインマップは、表示用の画像より大きければ、デコードの時点で表示用の画像と同じ大きさに縮める（`UltraHdrImageProcessor.GetGainMapDecodeSize`。表示用の画像は表示の大きさに縮めてデコードされるので、それより細かいゲインマップは画面に出ない）。縦横比が違うとき（EXIF の回転など）と、表示用の画像より小さいとき（Pixel の 4 分の 1 など）は元の大きさのまま。試料（Lightroom の 12MP、ゲインマップも 12MP の 3 チャンネル）では、1 枚のテクスチャが 70MB から 44MB に、作る時間が 25ms から 17ms になり、ゲインマップのデコードは 150ms から 170ms ほどに増えた（別のスレッド）。ベースの色空間のままかける（`pow(g, 1/gamma)`）。
- ゲインのかけ具合: 表示の余裕 = log2(モニターの最大の明るさ / SDR の白)、重み = (余裕 - `HDRCapacityMin`) / (`HDRCapacityMax` - `HDRCapacityMin`) を 0〜1 に収めたもの。SDR の出力では 0。
- 出力の色空間は子ウィンドウのいるモニターで決める（`ApplyColorSpace`）。HDR かどうかと最大の明るさは、毎回新しい DXGI の factory で読む（`HdrDisplayEnvironment.TryGetOutputDescription`。スワップチェーンから辿れる出力は、デバイスを作ったときの factory の情報で、Windows で HDR を切り替えても古いまま）。SDR の白は、HDR の出力ではそのモニターの「SDR コンテンツの明るさ」（`TryGetMonitorDisplayState`）、SDR の出力では 80nits（1.0 がモニターの白）。
- スワップチェーンの形式は、作るときのモニターが HDR なら R10G10B10A2、そうでなければ FP16。あとで設定やモニターが変わっても作り直さない（作り直すと絵が無くなる時間ができる）。R10G10B10A2 は HDR10 か G22（sRGB）、FP16 は HDR でも SDR でも scRGB（SDR のときはシェーダーが線形の値を書く、`_isSdrLinear`）。HDR でないモニターでも、子ウィンドウのまま SDR で出す（依頼者の決定。隠すと、モニターをまたぐたびに子ウィンドウの表示が変わり、黒や SDR の絵が挟まる原因になるため）。
- HDR10 のメタデータの明るさは、10 ビット以上なら 1000nits（モニターが受け取ったメタデータで明るさの合わせ方を変えることがあり、見え方を変えないため固定）。
- 色空間を決め直すきっかけ: 子ウィンドウのいるモニターが変わった（親の `WM_WINDOWPOSCHANGED`）、`WM_DISPLAYCHANGE`、1000ms ごとの見張り（`OnWatch`）でモニターの表示の状態（HDR の状態、SDR の白）が変わった。SDR コンテンツの明るさのスライダーでは `WM_SETTINGCHANGE` が来ないので、見張りで拾っている。
- デバイスの消失（`Present` の失敗、描画中の例外、`ResizeBuffers` の失敗、テクスチャを作るスレッドの失敗、見張り）に気づいたら、テクスチャ、シェーダー、デバイスを作り直す（`RecoverDevice`）。前のスワップチェーンは、新しいデバイスで次の絵を描く直前まで残す。

### 背景（`HdrViewBackground`）
- 表示エリアの背景（`PageFrameBackground`）は、下の単色（`Bg1Brush`）と、その上に重ねる模様か画像（`Bg2Brush`）の 2 層になっている。子ウィンドウは、画像を描く前に背景だけを子ウィンドウ全体に描く（シェーダーの `flags.w`）。設定の種類（`BackgroundType`）ではなく、付いているブラシを読み取って決める（`HdrViewBackground.CreateArea`）。読み取れるのは単色、市松模様（`CheckBrushes.xaml` と `CanvasBackgroundSource.CreateCheckerBrush` の作り）、画像（`BrushSource.CreateFrontBrush` の作り）。それ以外のブラシは描かず、下の単色だけになる。
- 模様と画像の位置は、背景の要素（`PageFrameBackground`）の左上を基準に、子ウィンドウから見たデバイスピクセルで求める。背景の要素は `MainViewPanel` 全体を覆い、子ウィンドウは余白（`MainViewMargin`）の内側にいるので、両者の左上はずれることがある。表示エリアの市松模様とタイルの画像は、ブラシの `Transform`（DPI に合わせた倍率）で画面の 1 画素に合わせてあるので、子ウィンドウでもデバイスピクセルで描く。タイルの画像が画面の 1 画素に 1 画素で対応するときは補間しないで読む。
- 背景の画像は、ページの画像と同じテクスチャの置き場所で作る。作業用のスレッドで読むので凍結された画像が要り、`CanvasBackgroundSource.UpdateBackgroundBrush` で上の層のブラシを凍結する（`Clone()` は中の画像も凍結されていない複製にするため）。テクスチャができるまでは前の絵を出したまま待つ（`hold ... pending=[texture:background]`）。作れなかったときは、画像を描かずに下の単色だけで描く。
- 透過画像は、シェーダーの中で、その画素の位置の背景の色を求めて合成する（`UnderImage`）。ページの背景（`PageBackgroundSource`）は、WPF が画像の後ろに敷いている四角（`ImageContentControl.PageBackgroundElement`、`Margin` 1）の 3 隅から位置を求めるので、ズームや回転に付いてくる。格子模様の 1 マスは、その四角の幅と高さに対する割合で持つ。重ね方は WPF と同じで、表示エリアの背景、ページの背景、画像の順に sRGB の値のまま混ぜる（プロファイル付きと浮動小数点の画像は、今までどおり線形の値で混ぜる）。
- 描き直しのきっかけ: `PageFrameBackground.BackgroundChanged`（背景のブラシの差し替え。ブラシの差し替えではレイアウトが変わらないため）、ページの背景の設定（`PageBackgroundColor`、`IsPageBackgroundChecker`）の変化。

### ページの表示まわりの HDR の分岐
- `PageFrameContext.IsReadyToPageMove`: HDR 表示では常に有効（読み込み前に次のコンテナが選ばれ、読み込み中の画面が見えたため）。読み込み中の画面にファイル名と進捗が出なくなる。パノラマでは無効。
- `PageFrameBox`: HDR 表示ではフェードをやめてすぐ切り替える。パノラマでないときは選択中以外のコンテナを隠す（`KeepOnlyContainerVisible`。子ウィンドウは表示されているコンテナの中身をすべて描こうとするため）。パノラマではすべて表示する（`UpdateContainerVisibilityInHdr`）。HDR 表示を切り替えたときもコンテナの表示を合わせる（`UpdateContainerVisibilityForHdr`）。
  - 直す前のパノラマで隣のページが見えていたのは、ページ送りのたびに `PageFrameContainerFiller` が作り直しの印の付いた隣のコンテナを `SetStable(true)` で表示に戻していたため。`SetStable` は `IsHitTestVisible` を戻さないので、隣のコンテナは `GetViewContainer`（画面の中央のページを選び直す処理）の候補から外れたままだった。
  - パノラマで速くページを送ると、読み込みが追いつくまで前の絵を出したまま止まる（実機のログで約 850ms）。決まりどおりの動き。
- `PageFrameContainer.SetStable`: HDR 表示では、選択中のコンテナは読み込み前でも畳まない。起動直後や遠くのページへ飛んだときは、選択中のコンテナが読み込み前のページを受け持つ（ログの `HDRDBG: Keep container visible while unstable in HDR mode.`）。選択中以外は隠しているので、ここで畳むと見えるページが無くなり、子ウィンドウが隠れて（`mode hidden reason=empty`）背景が見える。
- `PageFrameContainer.AttachContent` / `EndContentTransition`: HDR 表示では切り替え用の差し替え先を通さず、すぐ入れ替える。差し替え先を通すと、不透明度 0 の新しい中身と入れ替え待ちの古い中身が両方とも表示中になり、`CollectScene` は不透明度を見ないので両方を描く対象にしてしまう。
- ページの削除のあとは、読み込みを待たずに選択を切り替える（`forceSelection`）。末尾のページを削除したときは、操作できない状態でもページのコンテナを仮に選ぶ（`SelectTargetNode`。Debug ビルドの `Debug.Assert` で落ちたため）。
- `PageFrameContainerCollection.SetDirty`: 使い回し用に取っておいたコンテナ（`_recycledContainers`）にも作り直しの印を付ける（HDR 表示のオフのあいだに作った SDR の中身が残らないように）。
- 読み込み前に作ったページ要素は、大きさとして直前のページの大きさ（`PageContent.UndefinedSize`）を仮に持つ。`ViewContent.LoadViewSourceAsync` は、そのあいだ（`PageDataSource.PictureInfo` が null）は要求サイズを `Size.Empty`（元の大きさ）にする。仮の大きさで作ると、先読みの外へ飛んだとき（Home キーなど）に縦横比の違う引き伸ばされた絵ができ、子ウィンドウはビットマップの縦横比で描くので、横長の画像が一瞬縦長に出た。
- このフォークでは `PageFrameContainerFactory.Update` が別ページでも `PageFrameContent` を使い回す（upstream は `IsMatch` のときだけ）。そのため `PageFrameTransformAccessor.SetSourceKey` でズーム・パンのキーを付け替え、`ResetPerSlotTransform` で前のページのズーム・パンを消している。

### 起動の高速化
- 起動時間の計測は `StartupLog`（`Mark` は直前の行からの差分、`Span` は区間の長さ）と `StartupDispatcherProbe`。マークは起動の各段階に入っていて、`StartupLog.Finish`（`MainWindow` の `ContentRendered` の終わり）のあとは何も出さない。ラベルの文字列を作る手間を省くときは `StartupLog.IsEnabled` を見る。
- `App` のコンストラクター（いちばん早く動くところ）で、次の順に始める。
  1. `StartupGCSuppressor.Start`: 起動のあいだ GC を止める（`GC.TryStartNoGCRegion`、96MB）。起動中の確保は 36MB ほどで、止めないと GC が 2 回起きて 30ms ほど止まっていた。`StartupLog.Finish` の前に戻す。確保が 96MB を超えたら自動で解除され、普段どおり GC が動く。
  2. `AppSettings.Current` を読む。`AppSettings` は設定のデシリアライズと同じ `JsonSerializerOptions` を使うので、次の事前準備と同時に読むと JSON の処理の準備を取り合って遅くなる。ここで失敗したら、あとで使うときにもう一度読み、そこで例外になる。
  3. `UserSettingTools.WarmUpDeserializer` を別スレッドで始める（`UserSetting` の型情報の準備。R2R でも JSON のライブラリのジェネリックを NeeView の型で使う分は前もって作れず、JIT になる）。`UserSetting` と `Config` のプロパティの型ごとに、最大 4 スレッドで並行して作る。
     - `CreateDeserializeOptions` で `MakeReadOnly(populateMissingResolver: true)` を呼んでおく。確定前のオプションでは `GetTypeInfo` が `TypeInfoResolver` 無しで失敗する。以前は `AppSettings` が先にオプションを使っていたおかげで、たまたま準備が効いていた。
  4. `StartupRenderWarmUp.Start`: WPF の描画の準備。WPF はウィンドウを初めて表示するとき、最初の描画が終わるまで UI スレッドを待たせる。最初の描画では描画用スレッドが GPU デバイスを作るので、メインウィンドウの最初の `SetWindowPlacement`（`SW_RESTORE` で表示される）で 150ms ほど止まっていた（UI スレッドの `cpu` は増えず、`pcpu` だけ増える）。そこで別の STA スレッドで透明な 1x1 のウィンドウ（`HwndSource`、主ディスプレイの (0,0)、`WS_EX_LAYERED` / `TRANSPARENT` / `TOOLWINDOW` / `NOACTIVATE`）を表示し、デバイスを先に作らせる。画面と重ならないウィンドウは描画されないことがあるので、画面の中に置いている。デバイスは使うウィンドウが無くなると捨てられることがあるので、`ContentRendered` で `Stop` するまで閉じない。ソフトウェアレンダリングの設定のときは行わない。
- `App.InitializeAsync` で始める別スレッドの処理
  - `TrueHdrPresentationProbe`（`D3D11CreateDevice` に 170ms ほどかかる）: `StartupRenderWarmUp.WhenFirstRendered` のあとに始める。描画の準備と同時に GPU デバイスを作ると、互いに遅くなっていた（準備の最初の描画が 60ms ほど遅れ、それを UI スレッドが `MainWindow` の XAML の読み込みの頭で待っていた）。`Capability` や `WaitAsync` を確認の前に呼んだときは、その場で確認を始めて待つ。`MainWindow` の `ContentRendered` は `WaitAsync` を待ってから `HdrSharedDevice.Prewarm` / `ReleaseRetainedIfUnused` を呼ぶ（確認より先に `ReleaseRetainedIfUnused` を呼ぶと、あとで `TryAdopt` されたデバイスが残ってしまうため）。
  - `HdrViewPresenter.PrecompileShaders`: HLSL のコンパイル（70ms ほど）を先に済ませる。以前は `BuildWindowCore` の `CreatePipeline` で、メインウィンドウの最初のレイアウトの途中（`MainView` が見た目の木につながるとき）に UI スレッドで行っていた。`CreatePipeline` は `GetShaderByteCode` で結果を受け取る。コンパイルの失敗は、そこで例外として `CreatePipeline` の `catch` に届く。
  - `Database.Current`（`Cache.db`、開くのに 40〜90ms）: `UserSettingTools.Restore` のあと（場所が設定で決まるため）に開いておく。起動の最後に本棚がフォルダーの設定を引くとき（`FileResolver.GetOldPath`）に使う。
- `QuerySchemeExtensions.GetScheme` は `ToLowerInvariant()` を使う。カルチャー付きの `ToLower()` は、初回にそのカルチャーで大文字小文字を無視した比較を 1 回行うため（ASCII の大文字小文字が普通どおりかの確認）、日本語の照合の準備で 100ms ほどかかっていた。起動中にカルチャー付きの文字列の比較を足すと、同じだけかかる。
- 準備が間に合わずに待ったときは、ログに `TrueHdrPresentationProbe.Capability: wait`、`HdrViewPresenter.GetShaderByteCode: wait` が出る。
- 試して効かなかったこと: UI スレッドの描画の仕組みを先に作るため `App` のコンストラクターで `RenderCapability.Tier` を読む（そこで 126ms 待ち、全体では遅くなった）。

### スイッチ（環境変数 / AppContext）
- `NEEVIEW_HDR_OUTPUT_PROBE` / `NeeView.HdrOutputProbe`: 画面に送られた絵の記録（`HDROUT`、Desktop Duplication）。DWM の動きが少し変わる可能性がある。
- `NEEVIEW_HDR_SKIP_HDR10_METADATA` / `NeeView.HdrSkipHdr10Metadata`: HDR10 のメタデータを設定しない。
- `NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN` / `NeeView.HdrParentKeepClipChildren`: 親の `WS_CLIPCHILDREN` を外さない。
- `NEEVIEW_HDR_KEEP_CHROME_SETTEXT` / `NeeView.HdrKeepChromeSetText`: `HdrWindowTextGuard` を無効にする。

## 既知の制限と、追わないと決めたこと
- デバイスの消失の処理は、実機で一度も通っていない（`Win + Ctrl + Shift + B` では表示用のデバイスは消えなかった）。めったに起きないので、依頼者の判断で確かめない。
- グラフィックスドライバーの再起動のあいだ、見張りの `QueryDisplayConfig` が UI スレッドを止める（431ms の例あり）。DPI の変化の途中で一時的に大きくなったバッファ（`6004x3746` の例）は、スワップチェーンを作り直すまで縮めない。どちらも依頼者の判断で対応しない。
- Windows の HDR をオンにした直後、DXGI の最大の明るさが普段と違う値（`1107nits`、普段は `1030nits`）になり、数十秒後に戻る。見張りは最大の明るさを見ていないので追従しない。試料ではゲインのかけ具合が変わらない。
- 2 台のモニターにまたがっているあいだは、ウィンドウの中央が無いほうのモニターでは SDR の白が合わない（1 枚の絵なので描き分けられない）。
- HDR 表示のオフで、高速で画像を切り替えた直後は、読み込みを待つぶん子ウィンドウを隠すのが遅れる（`load=` の中央値 200ms）。そのあいだは HDR の絵が出たまま。
- 3 チャンネルのゲインマップは 1 画素 4 バイト（BGRA）で持つ（GPU に 8 ビット 3 チャンネルの形式が無い）。
- 背景の画像は、元の大きさのテクスチャを線形補間で読む（ミップマップは無い）。大きい画像を Uniform などで大きく縮めると、WPF の描き方と細部の見え方が違う可能性がある。確かめていない。ブラシの `Transform` は拡大縮小と平行移動だけを見る。ブラシの `Opacity` と、`Bg1Brush` の不透明度は見ない。
- 表示の余裕を超える明るさは、モニター側で頭打ちになる（なめらかに丸める処理は無い）。
- 対象外: ICC の `cicp` タグ、ISO 21496-1 のメタデータ、`BaseRenditionIsHDR=True`（ログだけ出す）、ゲインマップの縦横比が元の画像と違うとき（EXIF の回転。ログだけ出す）。
- `ColorConvertedBitmap` の変換が、WPF のデコード時の変換と同じ見た目になるかは確かめていない。
- 親の `WS_CLIPCHILDREN` を外すと、ほかの子ウィンドウ（動画再生など）の上に WPF が描くおそれがある。依頼者は動画再生を使わないので許容。
- `HDROUT`: 回転させたモニター（依頼者の `DISPLAY2` は `Rotate270`）で 5 点の上下の順番が合っているかは確かめていない。最小化しているあいだは `output not found` が 500ms ごとに出る。
- 起動中（画像を出す前）に `HDRWIN: visible-removed` が 2 回出る理由は確かめていない。見た目への影響は無い。
- `UserSettingTools.WarmUpDeserializer` の並行化は、準備そのものを 250ms から 156ms に縮めたが、入れた時点では起動の完了までの時間に差が出なかった（そのときは描画の準備の待ちに追いつかれていた）。そのあと `TrueHdrPresentationProbe` の開始を遅らせてその待ちは無くなったが、並行化だけを外して比べ直してはいない。
- `StartupRenderWarmUp` の 1x1 のウィンドウは主ディスプレイに置くので、メインウィンドウが別の GPU につながったモニターに出る構成では、先に作ったデバイスが使われない可能性がある。確かめていない。依頼者の環境では、起動したときの表示に問題が無いことを確認済み。
