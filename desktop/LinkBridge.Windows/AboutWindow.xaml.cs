using System.Windows;
using LinkBridge.Core;

namespace LinkBridge.Windows;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "版本 " + UpdateService.CurrentVersion;
    }
}
