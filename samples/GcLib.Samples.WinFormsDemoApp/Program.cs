using System;
using System.CommandLine;
using System.IO;
using System.Windows.Forms;

namespace WinFormsDemoApp;

static class Program
{
    /// <summary>
    /// The main entry point for the application.
    /// </summary>      
    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // Define command-line options for the application.

        // Define an option for the configuration file.
        Option<FileInfo> fileOption = new("--file", "-f") 
        { 
            Description = "The configuration file to load at startup" 
        };

        // Define an option for the device classes to register.
        Option<string[]> deviceClassOption = new("--device", "-d")
        {
            Description = "The device class(es) to register",
            AllowMultipleArgumentsPerToken = true
        };

        // Create a root command with the defined options.
        RootCommand rootCommand =
        [
            with("WinFormsDemoApp"),
            fileOption,
            deviceClassOption
        ];

        // Set the action to be performed when the command is invoked.
        rootCommand.SetAction(parseResult =>
        {
            FileInfo? file = parseResult.GetValue(fileOption);
            string[]? deviceClasses = parseResult.GetValue(deviceClassOption);

            // Launch the application with the parsed values.
            Application.Run(new WinFormsDemoApp(file, deviceClasses));
        });

        // Invoke the command-line parser with the provided arguments.
        rootCommand.Parse(args).Invoke();
    }
}
