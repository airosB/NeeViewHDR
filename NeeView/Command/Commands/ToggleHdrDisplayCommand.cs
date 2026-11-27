using NeeView.Properties;
using System;
using System.Diagnostics;
using System.Windows.Data;

namespace NeeView
{
    public class ToggleHdrDisplayCommand : CommandElement
    {
        public ToggleHdrDisplayCommand()
        {
            this.Group = TextResources.GetString("CommandGroup.Effect");
            this.ShortCutKey = new ShortcutKey("Ctrl+Shift+H");
            this.IsShowMessage = true;

            this.ParameterSource = new CommandParameterSource(new ToggleCommandParameter());
        }

        public override BindingBase CreateIsCheckedBinding()
        {
            return new Binding(nameof(ImageStandardConfig.IsHdrDisplayEnabled))
            {
                Mode = BindingMode.OneWay,
                Source = Config.Current.Image.Standard,
            };
        }

        public override string ExecuteMessage(object? sender, CommandContext e)
        {
            var state = CommandElementTools.GetState(e, Config.Current.Image.Standard.IsHdrDisplayEnabled);
            return GetStateExecuteMessage(state);
        }

        public override bool CanExecute(object? sender, CommandContext e)
        {
            return !NowLoading.Current.IsDisplayNowLoading;
        }

        [MethodArgument("ToggleCommand.Execute.Remarks")]
        public override void Execute(object? sender, CommandContext e)
        {
            var state = CommandElementTools.GetState(e, Config.Current.Image.Standard.IsHdrDisplayEnabled);
            Config.Current.Image.Standard.IsHdrDisplayEnabled = state;

            try
            {
                // Clear all HDR synthesis caches on every toggle to avoid stale SDR/HDR mixes.
                UltraHdrImageProcessor.ClearCaches();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR toggle maintenance error (ClearCaches): {ex.Message}");
            }

            try
            {
                // Unload all mapped ViewSources so stale image data does not survive on
                // non-visible pages and appear when navigating back.
                PageFrameBoxPresenter.Current.ValidPageFrameBox?.ViewSourceMap.UnloadAll();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR toggle maintenance error (UnloadAll): {ex.Message}");
            }

            try
            {
                Book.Default?.BookMemoryService.CleanupDeep();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR toggle maintenance error (CleanupDeep): {ex.Message}");
            }
        }
    }
}
