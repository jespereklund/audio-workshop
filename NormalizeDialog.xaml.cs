using System.Globalization;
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

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(VolumeTextBox.Text, NumberStyles.Float,
                CultureInfo.CurrentCulture, out var volumePercent) ||
            !double.IsFinite(volumePercent) || volumePercent < 0 || volumePercent > 100)
        {
            ValidationMessage.Visibility = Visibility.Visible;
            VolumeTextBox.Focus();
            VolumeTextBox.SelectAll();
            return;
        }

        VolumePercent = volumePercent;
        NormalizeChannelsTogether = NormalizeChannelsTogetherCheckBox.IsChecked == true;
        DialogResult = true;
    }
}
