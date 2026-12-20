using System.Windows;

namespace AudioEditor;

public partial class NormalizeDialog : Window
{
    public double VolumePercent { get; private set; }
    public bool NormalizeChannelsTogether { get; private set; }

    public NormalizeDialog()
    {
        InitializeComponent();
    }

    private void Process_Click(object sender, RoutedEventArgs e)
    {
        VolumePercent = VolumeSlider.Value;
        NormalizeChannelsTogether = NormalizeChannelsTogetherCheckBox.IsChecked == true;
        DialogResult = true;
    }
}
