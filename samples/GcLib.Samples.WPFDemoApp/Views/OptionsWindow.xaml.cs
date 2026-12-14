using MahApps.Metro.Controls;
using System.Windows;

namespace WPFDemoApp.Views;

/// <summary>
/// Window exposing user options for application.
/// </summary>
public partial class OptionsWindow : MetroWindow
{
    public OptionsWindow()
    {
        InitializeComponent();

        Owner = Application.Current.MainWindow;
    }
}