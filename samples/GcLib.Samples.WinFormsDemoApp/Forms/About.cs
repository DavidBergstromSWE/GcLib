using System;
using System.Reflection;
using System.Windows.Forms;

namespace WinFormsDemoApp;

/// <summary>
/// About window for displaying application and author information.
/// </summary>
public partial class About : Form
{
    /// <summary>
    /// Open window, displaying application and author information.
    /// </summary>
    public About()
    {
        InitializeComponent();

        FormBorderStyle = FormBorderStyle.FixedSingle;

        // Add title with version info.
        string assemblyName = Assembly.GetExecutingAssembly().GetName().Name;
        Version version = Assembly.GetExecutingAssembly().GetName().Version;
        Text = $"{assemblyName}";

        // Text to be shown in window.
        // Build number is the number of days since 2000-01-01 (wildcard assembly version).
        DateOnly buildDate = new DateOnly(2000, 1, 1).AddDays(version.Build);
        TitleLabel.Text = $"{assemblyName} v{version.Major}.{version.Minor} (build {version.Build}, {buildDate:yyyy-MM-dd})";
        DescriptionLabel.Text = "Simple WinForms demo app for GcLib library.";
        CopyrightLabel.Text = "Copyright " + Convert.ToChar(169) + " " + buildDate.Year;
        CompanyLabel.Text = "MySimLabs";
        AuthorLabel.Text = "David Bergström";
        LinkLabel.Text = "david.bergstrom@mysimlabs.com";
    }

    /// <summary>
    /// Close window.
    /// </summary>
    private void OKbutton_Click(object sender, EventArgs e) => Close();
}