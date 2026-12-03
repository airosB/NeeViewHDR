using CommunityToolkit.Mvvm.ComponentModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace NeeView
{
    /// <summary>
    /// NormalInfoMessageView.xaml の相互作用ロジック
    /// </summary>
    [INotifyPropertyChanged]
    public partial class NormalInfoMessageView : UserControl
    {
        private NormalInfoMessageViewModel? _vm;


        public NormalInfoMessageView()
        {
            using (StartupLog.Span("NormalInfoMessageView.InitializeComponent"))
            {
                InitializeComponent();
            }
            this.Root.DataContext = this;
        }


        public NormalInfoMessage Source
        {
            get { return (NormalInfoMessage)GetValue(SourceProperty); }
            set { SetValue(SourceProperty, value); }
        }

        public static readonly DependencyProperty SourceProperty =
            DependencyProperty.Register("Source", typeof(NormalInfoMessage), typeof(NormalInfoMessageView), new PropertyMetadata(null, SourceChanged));

        private static void SourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is NormalInfoMessageView control && control.Source != null)
            {
                control.VM = new NormalInfoMessageViewModel(control.Source);
            }
        }

        public NormalInfoMessageViewModel? VM
        {
            get { return _vm; }
            private set { SetProperty(ref _vm, value); }
        }

    }
}
