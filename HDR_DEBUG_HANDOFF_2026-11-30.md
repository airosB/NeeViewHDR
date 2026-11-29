# HDR DEBUG HANDOFF 2026-11-30

## 1. 目的
この文書は、別エージェントが最短でHDR再発デバッグを再開できるように、
- 最新の再発事実
- すぐ使える再現/抽出コマンド
- ログの読み方
- 次アクション
- コピペ用の指示文
をまとめた即時引き継ぎパックである。

## 2. 最新ステータス（この状態から開始）
- ユーザー報告: 再発。
- 最新抽出ファイル: `artifacts/hdrdiag/_latest_extract_repro_user_report_tail8000.txt`
- 主要サマリ:
  1. `HDRGEN: requested generation=2`
  2. `HDRGEN: ready generation=0`
  3. `HDRGEN: committed generation=0`
  4. `HDRGEN: watchdog-timeout=2`
  5. `Keep current HDR frame while next source is loading=0`
  6. `Suppress swapchain continuation for non-ready HDR source=3`

重要解釈:
1. 旧フレーム維持経路は現時点で主因ではない（count=0）。
2. 主因候補は「ReadyForDisplay未発火により遷移commitが成立しないこと」。
3. watchdogは監視用途のみ。強制コミットへ戻すのは禁止。

## 3. 直近変更履歴（再発後まで反映）
1. `ViewContent` のHDR維持条件を `IsReadyToPageMove` から `ViewScrollContext.IsScrolling()` へ切替済み。
2. `HdrSwapChainImageContentControl` の安定出力待ちを `RequiredStablePresentedOutputFrames=2 -> 1` へ緩和済み。
3. `ImageViewContentStrategy` の watchdog 強制コミットは無効（forcedCommit=false維持）。
4. previous snapshot/backplate は無効化済み（`source=disabled`）。

## 4. 再現・抽出の標準コマンド
作業ディレクトリ: `D:\Node\NeeViewHDR`

### ビルド
```powershell
dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal
```

### 再現後の抽出（推奨）
```powershell
./tools/HdrDiag/Extract-HdrTimeline.ps1 -TailLines 8000 | Tee-Object -FilePath artifacts/hdrdiag/_latest_extract_repro_agent_followup_tail8000.txt
```

## 5. ログの見方（最短トリアージ）
まず Summary を見る。次に時系列本文を見る。

### A. 遷移成立の可否
- キー:
  1. `HDRGEN: requested generation=`
  2. `HDRGEN: ready generation=`
  3. `HDRGEN: committed generation=`
  4. `HDRGEN: watchdog-timeout`
- 判定:
  1. `requested>0` かつ `ready=0` なら ReadyForDisplay 到達失敗を疑う。
  2. `ready>0` かつ `committed=0` なら commit抑止条件（inactive/stale）を疑う。

### B. ReadyForDisplay 発火経路
- キー:
  1. `HDRVIS: HDR-hold ready-host-only`
  2. `HDRDBG: Reveal host in HDR-hold without fallback overlap`
- 判定:
  1. これが0件なら `OnCurrentFramePresented` 側ゲート未達の可能性が高い。

### C. HDR継続可否
- キー:
  1. `HDRDBG: Suppress swapchain continuation for non-ready HDR source`
- 判定:
  1. 多発時は非HDRソース混在やpayload未準備遷移が増えている。

### D. 方針逸脱チェック
- キー:
  1. `forcedCommit=false`
  2. `HDR transition committed reason=watchdog`
- 判定:
  1. `reason=watchdog` が増えたら方針逸脱の疑い。

## 6. 最優先の調査ポイント
1. `HdrSwapChainImageContentControl.OnCurrentFramePresented` で、`ReadyForDisplay` が発火しない条件をログで特定する。
2. `IsHdrFrameHoldMode` 判定が遷移途中で false になるケースがないか確認する。
3. `outputWidth/outputHeight` 更新と `_stablePresentedOutputCount` の遷移を追跡する。
4. `ImageViewContentStrategy` で `ReadyForDisplay += handler` 後にイベント解除される経路（stale/invalidated）を確認する。

## 7. コード起点（読む順）
1. `NeeView/ViewContents/HdrSwapChainImageContentControl.cs`
2. `NeeView/ViewContents/ImageViewContentStrategy.cs`
3. `NeeView/ViewContents/ViewContent.cs`
4. `NeeView/ViewContents/HdrSwapChainHost.cs`

## 8. 次エージェント向け 指示文（コピペ用）
以下をそのまま使用:

---
NeeView HDR再発デバッグを引き継いでください。最初に `HDR_DEBUG_HANDOFF_2026-11-30.md`、次に `HANDOVER.md` と `HANDOVER_BOOTSTRAP.md` を読んでください。

制約:
1. watchdog を表示強制トリガへ戻さない（forcedCommit=false維持）。
2. HDR previousOverlay/backplate 再有効化は行わない。
3. 未Ready世代を可視コミットしない。

作業手順:
1. `dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal` を実行。
2. ユーザー再現後、`./tools/HdrDiag/Extract-HdrTimeline.ps1 -TailLines 8000 | Tee-Object -FilePath artifacts/hdrdiag/_latest_extract_repro_agent_followup_tail8000.txt` を実行。
3. Summaryで `requested/ready/committed/watchdog-timeout` を確認。
4. 時系列で `HDR-hold ready-host-only` と `Reveal host in HDR-hold ...` の有無を確認。
5. `ReadyForDisplay` 未発火の原因を `HdrSwapChainImageContentControl.OnCurrentFramePresented` 中心で特定し、最小修正を実装。
6. 修正後に再ビルドし、同手順で再抽出して `ready/committed` の改善を確認。

報告フォーマット:
1. 変更ファイル
2. 変更理由
3. 主要ログ差分（before/after の summary）
4. 残課題
---
