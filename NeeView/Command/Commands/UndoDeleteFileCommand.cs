using NeeView.Properties;

namespace NeeView
{
    public class UndoDeleteFileCommand : CommandElement
    {
        public UndoDeleteFileCommand()
        {
            this.Group = TextResources.GetString("CommandGroup.File");
            this.IsShowMessage = false;
        }

        public override void Execute(object? sender, CommandContext e)
        {
            FileIO.UndoDelete();
        }
    }
}
