using System.Windows;

namespace DupScout.App.Pages;

public partial class WelcomeWindow : Window
{
    public WelcomeWindow() { InitializeComponent(); }
    private void Start_Click(object sender, RoutedEventArgs e) { DialogResult = true; }
}
