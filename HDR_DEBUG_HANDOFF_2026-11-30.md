# HDR DEBUG HANDOFF 2026-11-30

## 1. 目的
この文書は、別エージェントが最短でHDR再発デバッグを再開できるように、
- 最新の再発事実
- すぐ使える再現/抽出コマンド
- ログの読み方
- 次アクション
- コピペ用の指示文
をまとめた即時引き継ぎパックである。

## 2. 最新ステータス（2026-11-30 セッション終了時点）
- **解決済み**: 高速 HDR+SDR 混在ナビゲーション中に約1秒間だけアスペクト比が崩れた SDR 画像が見える問題。
- 解決後の確認ログ サマリ（高速連打再現後）:
  1. `HDR transition committed reason=ready=1`（HDR 遷移が正常に完了）
  2. `aspect-mismatch-warning=0`
  3. `Suppress swapchain continuation for non-ready HDR source=3`（Suppress 自体は発生するが表示は正常）
  4. `forcedCommit=false=1`（watchdog 強制コミット抑止が有効）

残課題:
- P1「ベース先出し経路の抑制」と「Host/Fallback可視連続性改善」が未着手。
- watchdogは監視用途のみ。強制コミットへ戻すのは禁止。

## 3. 直近変更履歴（2026-11-30 セッション終了時点まで反映）
1. `ViewContent` のHDR維持条件を `IsReadyToPageMove` から `ViewScrollContext.IsScrolling()` へ切替済み。
2. `HdrSwapChainImageContentControl` の安定出力待ちを `RequiredStablePresentedOutputFrames=2 -> 1` へ緩和済み。
3. `ImageViewContentStrategy` の watchdog 強制コミットは無効（forcedCommit=false維持）。
4. previous snapshot/backplate は無効化済み（`source=disabled`）。
5. `BrushImageContentControl.CreateTarget`: `Stretch.Fill` → `Stretch.Uniform`（Suppress 経路のアスペクト比修正）。
6. `HdrSwapChainImageContentControl.CreateTarget` の `_fallbackRectangle`: 常に `Stretch.Uniform`（`initialPreferHdrPresentation ? Stretch.Uniform : Stretch.Fill` 条件式を撤去）。
7. `ViewContent.SetSource` の `pageChanged` ガード: `Content = null` のみ（`_strategy` はクリアしない）。`_strategy` を null にすると `OnSourceChanged` → `RequestLoadViewSource` 経路が途絶えてロードスタックが発生するため。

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

## 6. 次の調査ポイント（残P1）
1. **ベース先出し経路の抑制**: payload 未準備時の先行 SDR 表示を抑止する。HDR 準備完了前は現フレーム維持を徹底する。
2. **Host/Fallback 可視連続性改善**: fallback→host 切替の瞬間にギャップが生じない状態遷移へ見直す。
3. 上記が完了したら、`ReadyForDisplay` が稀に未発火になる経路の再現有無を確認する（`HDR transition committed reason=ready` のカウントが継続的に 0 になる場合は調査再開）。

## 7. コード起点（読む順）
1. `NeeView/ViewContents/HdrSwapChainImageContentControl.cs`
2. `NeeView/ViewContents/ImageViewContentStrategy.cs`
3. `NeeView/ViewContents/ViewContent.cs`
4. `NeeView/ViewContents/HdrSwapChainHost.cs`

## 8. 次エージェント向け 指示文（コピペ用）
以下をそのまま使用:

---
NeeView HDR デバッグを引き継いでください。最初に `HDR_DEBUG_HANDOFF_2026-11-30.md`、次に `HANDOVER.md` と `HANDOVER_BOOTSTRAP.md` を読んでください。

現在の状態:
- アスペクト比崩れ（SDRフォールバック）は解決済み。
- 残課題: P1「ベース先出し経路の抑制」「Host/Fallback可視連続性改善」（未着手）。

制約:
1. watchdog を表示強制トリガへ戻さない（forcedCommit=false維持）。
2. HDR previousOverlay/backplate 再有効化は行わない。
3. 未Ready世代を可視コミットしない。

作業手順:
1. `dotnet build NeeView/NeeView.csproj -c Debug -nologo -v minimal` を実行。
2. P1「ベース先出し経路の抑制」から着手する。
3. 実装後にユーザー再現を依頼し、`./tools/HdrDiag/Extract-HdrTimeline.ps1 | Tee-Object -FilePath artifacts/hdrdiag/_latest_extract_repro_agent_followup.txt` を実行。
4. Summaryで `HDR transition committed reason=ready`、`aspect-mismatch-warning`、`Suppress swapchain continuation` を確認。

報告フォーマット:
1. 変更ファイル
2. 変更理由
3. 主要ログ差分（before/after の summary）
4. 残課題
---
