using MahApps.Metro.Controls;
using System.Windows;

namespace WPFDemoApp.Views;

/// <summary>
/// Interaction logic for LogWindow.xaml
/// </summary>
public partial class LogWindow : MetroWindow
{
    public LogWindow()
    {
        InitializeComponent();

        Owner = Application.Current.MainWindow;
    }
}