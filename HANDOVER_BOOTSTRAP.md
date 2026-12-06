# HANDOVER BOOTSTRAP

## この文書の目的
この文書は、別セッションのエージェントが [HANDOVER.md](HANDOVER.md) とセットで受け取り、追加ヒアリングなしで実装と検証を開始するための初期条件をまとめる。

## 2026-12-03 追記
- 最新の状態は [HANDOVER.md](HANDOVER.md) の「2026-12-03」の節を正とする。P0・P1 は完了扱い。
- 以下の「現状実装の読み順」「ログ計測の埋め込みマップ」の行番号（`#L333` など）は 2026-11-30 時点のもので、`HdrSwapChainHost.cs` はその後大きく変わっている。行番号ではなくログの文字列（`HDRDBG:`、`HDRHOLD:` など）で検索すること。
- 子ウィンドウの引き継ぎのログは `HDRHOLD:`。デバッグスイッチに `NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN`（親ウィンドウの `WS_CLIPCHILDREN` を外さない）が加わった。

## 開始順（必須）
1. [HANDOVER.md](HANDOVER.md) の「2026-12-03」の節を読んで、現在の状態と方針制約を確認する。
2. その後に本ファイルの実行手順へ進む。

この順序を守る理由:
1. 既存方針（watchdog非強制、previousOverlay不採用）を壊さずに継続するため。
2. P0・P1 は完了扱いで、残りは HANDOVER.md の「既知の制限」と P2 のため。

## 受け入れ前提（最重要）
1. 品質優先: 未準備フレームを見せない。
2. 表示ゲートは1つ: ReadyForDisplay相当のみ。
3. 高速/低速をmsでは判定しない。要求世代とReady到達で判定する。
4. HDRでpreviousOverlayを有効化する案は採用しない。

詳細方針は [HANDOVER.md](HANDOVER.md) を正とする。

## 現状実装の読み順（最短）
1. [NeeView/ViewContents/ViewContent.cs](NeeView/ViewContents/ViewContent.cs#L333)
2. [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L95)
3. [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L171)
4. [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L84)
5. [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L333)
6. [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L956)

## 現在の挙動要約（実装起点）
- 読み込み中は、HDR経路でms閾値分岐を使わず、現フレーム維持（ready-gated）を優先する。
- Loadedでコントロールは再生成され、HDR遷移はオーバーレイ方式でコミットされる。
- 遷移コミットはReady経路のみを使用し、watchdogは監視ログ用途（forcedCommit=false）で運用する。
- Ready到達時でも、containerが非アクティブ（selected=false または activityVisible=false）なら可視コミットを抑止し、遷移リソース解放のみ行う。
- HDR表示有効時はPageMoveType.Fade経路を使わず、コンテナ遷移はScroll系へ固定する。
- 遅延ページ移動は要求世代ガードを持ち、キャンセル済みの古いMoveTo要求はUIスレッドで実行しない。
- HdrSwapChainImageContentControl内部でfallback/hostの可視状態を切り替える。
- Host側は初期化未完時にPresentをskipしdeferred retryする。

## 既知の論点（この引継ぎで固定）
1. ms閾値依存は廃止済み。再導入しない。
2. watchdog強制コミットは停止済み。監視用途から表示強制へ戻さない。
3. payload未準備でのベース先行表示は輝度ちらつき要因として抑止対象。
4. previousOverlayをHDRでも有効化する案は除外。

## ログ計測の埋め込みマップ

### 1) 遷移と判定（HDRDBG）
- ViewContentのLoading分岐ログ:
  - [NeeView/ViewContents/ViewContent.cs](NeeView/ViewContents/ViewContent.cs#L340)
  - [NeeView/ViewContents/ViewContent.cs](NeeView/ViewContents/ViewContent.cs#L346)
- 遷移オーバーレイ作成/コミット/watchdog:
  - [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L144)
  - [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L222)
  - [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L258)
- Host lifecycle / Present skip / deferred retry:
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L298)
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L343)
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L523)
- FirstFramePresented判定:
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L454)

### 2) 可視状態（HDRVIS）
- fallback/hostの可視状態遷移:
  - [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L114)
  - [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L301)
  - [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L377)

### 3) レンダーパス（HDRPATH）
- shader/copy fallback切替と出力情報:
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L568)

### 4) キャッシュ/アップロード（HDRCACHE）
- texture再利用・再作成、payload経路、prewarm:
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L973)
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L1057)
  - [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L1110)

### 5) フレーム診断（HDRFRAME）
- フレーム診断の有効化・間引き系:
  - [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L20)
  - [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L753)

## デバッグスイッチ（環境変数 / AppContext）
- Shader path無効化:
  - env: NEEVIEW_HDR_DISABLE_SHADER_PATH
  - switch: NeeView.HdrDisableShaderPath
  - 実装: [NeeView/ViewContents/HdrSwapChainHost.cs](NeeView/ViewContents/HdrSwapChainHost.cs#L267)
- 前面緑デバッグ:
  - env: NEEVIEW_HDR_DEBUG_FRONT_GREEN
  - switch: NeeView.HdrDebugFrontGreen
  - 実装: [NeeView/ViewContents/ImageViewContentStrategy.cs](NeeView/ViewContents/ImageViewContentStrategy.cs#L533)
- デバッグオーバーレイ:
  - env: NEEVIEW_HDR_DEBUG_OVERLAY
  - switch: NeeView.HdrDebugOverlay
  - 実装: [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L736)
- フレーム診断:
  - env: NEEVIEW_HDR_FRAME_DIAGNOSTICS
  - switch: NeeView.HdrFrameDiagnostics
  - 実装: [NeeView/ViewContents/HdrSwapChainImageContentControl.cs](NeeView/ViewContents/HdrSwapChainImageContentControl.cs#L753)

## ログ抽出ツール
- スクリプト: [tools/HdrDiag/Extract-HdrTimeline.ps1](tools/HdrDiag/Extract-HdrTimeline.ps1)
- 役割: 最新Log-*.txtを解決し、重要パターンを時系列抽出する。
- 既定抽出パターンには HDRVIS/HDRGEN/HDRPATH, PresentBitmap skipped, DeferredPresent retry/give up, FirstFramePresented, transition committed, watchdog observed timeout, forcedCommit=false を含む。
- 実行末尾で主要キーの件数サマリを出力する（ready/watchdogコミット比率、generation requested/ready/committed/invalidated 件数など）。

## 実行の最小手順
1. ビルド
```powershell
cd D:\Node\NeeViewHDR
dotnet build NeeView/NeeView.csproj -c Debug
```
2. 再現操作
- 低速単発切替
- 低速連続切替
- 高速連打切替
3. ログ抽出
```powershell
cd D:\Node\NeeViewHDR
powershell -ExecutionPolicy Bypass -File .\tools\HdrDiag\Extract-HdrTimeline.ps1
```

## 初回トリアージで見るべきログ
1. Present skip/retryが連続していないか
- キー: "PresentBitmap skipped", "DeferredPresent retry", "DeferredPresent give up"
2. 遷移コミット理由がwatchdogに偏っていないか
- キー: "HDR transition committed reason=watchdog", "HDR transition committed reason=ready"
3. 可視状態にギャップがないか
- キー: "HDRVIS: ... fb=Visible/Collapsed, host=Visible/Hidden"
4. upload/cachingが不安定でないか
- キー: "HDRCACHE: ... texture-reuse/texture-recreate"
5. レンダーパスが期待どおりか
- キー: "HDRPATH: mode=shader-ultrahdr|shader-scrgb|copy-fallback"
6. 世代追跡の破綻がないか
- キー: "HDRGEN: requested/ready/committed/invalidated-*", "watchdog-timeout", "forcedCommit=false"
- 判定: `requested` があるのに `ready` が 0 なら、ReadyForDisplay に届いていない。`ready` があるのに `committed` が 0 なら、コミットを止める条件（非アクティブ、古い世代）を疑う。
- ReadyForDisplay に届いていないときは、"HDRVIS: HDR-hold ready-host-only" と "HDRDBG: Reveal host in HDR-hold without fallback overlap" の件数を見る。0 件なら `OnCurrentFramePresented` 側の判定で止まっている可能性が高い。
- "HDR transition committed reason=ready" が続けて 0 件になるなら、ReadyForDisplay がまれに出ない問題（HANDOVER.md「以前の再発報告」）の調査を再開する。
- "HDRDBG: Suppress swapchain continuation for non-ready HDR source" が多いときは、HDR でない画像が混ざっているか、payload の準備ができる前に切り替えている。
7. 非アクティブ系列の可視コミット抑止が効いているか
- キー: "HDRGEN: ... inactive-commit-suppressed ..."
8. HDR時にFade経路へ入っていないか
- キー: PageChangeTypeの変化ログ（必要なら追加）と、フェード時特有の重複可視症状が再現しないこと
9. 遅延MoveToの旧要求が実行されていないか
- 観点: 高速連打時に選択遷移が逆行しないこと（必要に応じてPageFrameBoxDelayMoveに世代ログ追加）

## 実装開始時の変更方針（安全順）
1. 表示ゲート一本化（ReadyForDisplayのみ）
2. 要求世代ガード導入（最新世代以外を可視化しない）
3. watchdog強制コミット停止（監視用途へ）
4. fallback/hostの可視連続性調整
5. ms閾値（420ms）の撤去

## 受け入れチェックリスト
1. 黒ベタが切替中に出ない。
2. 旧フレーム一瞬復帰が出ない。
3. ベース先出し後HDR化の輝度段差が出ない。
4. 高速連打で最新Ready世代へ単調遷移する。
5. 低速/高速で同一ルールが成立する。

## 実装時の禁止事項
1. HDRでもpreviousOverlayを有効化しない。
2. watchdogを表示強制トリガに戻さない。
3. 未Ready世代を暫定表示しない。

## 追加で残すべきログ（今後の実装で追加）
1. generation系列の識別子（コンテナIDまたはstrategy ID）の同時出力
2. visibleGenerationId と latestGenerationId の同時出力（既存維持）
3. watchdog発火時の "forcedCommit=false" 明示（既存維持）

## 補足
- 本文書は運用起点であり、仕様決定は [HANDOVER.md](HANDOVER.md) を優先する。
- 実装者は最初のPR説明に、上記チェックリスト結果とログ抜粋を必ず添付する。

## 次セッション向け実行指示（短縮版）
1. [HANDOVER.md](HANDOVER.md) の「2026-12-03」の節と進捗サマリを確認する。P0・P1 は完了扱い。
2. 子ウィンドウの引き継ぎ（`HDRHOLD`）と、親ウィンドウの `WS_CLIPCHILDREN` を外す処理を維持する。
3. watchdogを表示強制に戻さない。未Ready世代を表示しない。HDR previousOverlay案は採用しない。
4. 変更後に `dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal` を実行する。
5. 高速連打を再現後、`powershell -ExecutionPolicy Bypass -File .\\tools\\HdrDiag\\Extract-HdrTimeline.ps1` を実行し、サマリ値をPR説明へ添付する。