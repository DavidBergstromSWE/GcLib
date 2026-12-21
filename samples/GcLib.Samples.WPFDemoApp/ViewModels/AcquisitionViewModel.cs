using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using GcLib;
using MahApps.Metro.Controls.Dialogs;
using Serilog;
using Serilog.Events;
using WPFDemoApp.Models;
using WPFDemoApp.Utilities.Dialogs;
using WPFDemoApp.Utilities.Messages;
using WPFDemoApp.Utilities.Services;

namespace WPFDemoApp.ViewModels;

/// <summary>
/// Models a view for handling acquisition and recording of image data from an input (device) channel.
/// </summary>
internal sealed partial class AcquisitionViewModel : ObservableRecipient
{
    #region Fields

    /// <summary>
    /// Service providing windows and dialogs.
    /// </summary>
    private readonly IMetroWindowService _windowService;

    /// <summary>
    /// Service providing dispatching and running of actions onto the UI thread.
    /// </summary>
    private readonly IDispatcherService _dispatcherService;

    /// <summary>
    /// Service providing access to application settings.
    /// </summary>
    private readonly ISettingsService _settingsService;

    /// <summary>
    /// Measures the elapsed time of recording operations.
    /// </summary>
    private readonly Stopwatch _recordingStopwatch = new();

    /// <summary>
    /// Provides timer ticks for recording updates at 10-millisecond intervals.
    /// </summary>
    private readonly DispatcherTimer _recordingTimer = new() { Interval = TimeSpan.FromMilliseconds(10) };

    /// <summary>
    /// True if an active acquisition is currently being aborted.
    /// </summary>
    private bool _isAborting;

    #endregion

    #region Properties

    /// <summary>
    /// Indicates that view is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; private set; }

    /// <summary>
    /// Indicates that binary filenames will be auto-generated (by current date and time).
    /// </summary>
    public bool AutoGenerateBinaryFileNames
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
                _settingsService.Current.AutoGenerateBinaryFilePath = value;
        }
    }

    /// <summary>
    /// Indicates that binary filenames will be auto-generated (by current date and time).
    /// </summary>
    [ObservableProperty]
    public partial bool AutoGenerateVideoFileNames { get; set; }

    /// <summary>
    /// Indicates that a recording is currently running.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRecording { get; private set; }

    /// <summary>
    /// Elapsed recording time in minutes, seconds, and milliseconds.
    /// </summary>
    [ObservableProperty]
    public partial string RecordingTime { get; private set; } = "00:00.000";

    /// <summary>
    /// Indicates that an acquisition (either live view or recording) is currently running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand), nameof(StopCommand), nameof(RecordCommand))]
    [NotifyPropertyChangedRecipients]
    public partial bool IsBusy { get; private set; }

    /// <summary>
    /// Input (device) channel.
    /// </summary>
    public AcquisitionModel AcquisitionChannel { get; }

    #endregion

    #region Constructors

    /// <summary>
    /// Instantiates a new model for a view handling image acquisition and recording.
    /// </summary>
    /// <param name="dialogService">Service providing windows and dialogs.</param>
    /// <param name="dispatcherService">Service providing dispatching and running of actions onto the UI thread.</param>
    /// <param name="device">Device channel.</param>
    /// <param name="imageChannel">Image data source.</param>
    public AcquisitionViewModel(IMetroWindowService dialogService, IDispatcherService dispatcherService, ISettingsService settingsService, DeviceModel device, ImageModel imageChannel)
    {
        // Get required services.
        _windowService = dialogService;
        _dispatcherService = dispatcherService;
        _settingsService = settingsService;

        // Register eventhandler to update recording time.
        _recordingTimer.Tick += (_, _) => UpdateRecordingTime();

        AutoGenerateBinaryFileNames = _settingsService.Current.AutoGenerateBinaryFilePath;

        // Instantiate acquisition channel.
        AcquisitionChannel = new AcquisitionModel(device, imageChannel, _settingsService);

        // Register eventhandlers to acquisition channel.
        AcquisitionChannel.AcquisitionStopped += Channel_AcquisitionStopped;
        AcquisitionChannel.FrameDropped += Channel_FrameDropped;
        AcquisitionChannel.AcquisitionAborted += Channel_AcquisitionAborted;
        AcquisitionChannel.RecordingAborted += Channel_RecordingAborted;

        // Register eventhandler to input device.
        device.PropertyChanged += DeviceModel_PropertyChanged;

        // Register eventhandler to image processing exceptions.
        imageChannel.ProcessingException += ImageModel_ProcessingException;

        // Instantiate commands.
        PlayCommand = new AsyncRelayCommand(PlayAsync, CanAcquire);
        StopCommand = new AsyncRelayCommand(StopAsync, () => IsBusy);
        RecordCommand = new AsyncRelayCommand(RecordAsync, CanAcquire);

        // Activate viewmodel for message sending/receiving.
        IsActive = true;
    }

    #endregion

    #region Commands

    /// <summary>
    /// Relays a play command from the UI, for starting an acquisition.
    /// </summary>
    public IAsyncRelayCommand PlayCommand { get; }

    /// <summary>
    /// Relays a stop command from the UI, for stopping an acquisition or recording.
    /// </summary>
    public IAsyncRelayCommand StopCommand { get; }

    /// <summary>
    /// Relays a record command from the UI, for starting a recording.
    /// </summary>
    public IAsyncRelayCommand RecordCommand { get; }

    #endregion

    #region Public methods

    /// <summary>
    /// Start acquisition.
    /// </summary>
    public async Task PlayAsync()
    {
        Log.Information("Live view started");

        try
        {
            await AcquisitionChannel.StartAcquisitionAsync();
            IsBusy = true;
        }
        catch (Exception ex)
        {
            await StopAsync();
            _ = _windowService.ShowMessageDialog(this, "Acquisition error!", ex.Message, MessageDialogStyle.Affirmative, MetroDialogHelper.DefaultSettings);
        }
    }

    /// <summary>
    /// Start recording.
    /// </summary>
    public async Task RecordAsync()
    {
        Log.Information("Recording started");

        // Show warning dialog to user that files will be overwritten (with yes or no choices).
        if (AutoGenerateBinaryFileNames == false && File.Exists(AcquisitionChannel.BinaryFilePath))
        {
            var result = _windowService.ShowMessageDialog(this, "Warning!", "File already exists! Overwrite?", MessageDialogStyle.AffirmativeAndNegative, MetroDialogHelper.DefaultSettings);
            if (result == MessageDialogResult.Negative)
            {
                Log.Information("Recording cancelled");
                return;
            }
        }

        IsRecording = true;

        // Generate common substring based on current time and date.
        string dateTimeSubString = $"_{DateTime.Now:yyyyMMddHHmmssfff}";

        try
        {
            await AcquisitionChannel.StartRecordingAsync(AutoGenerateBinaryFileNames ? dateTimeSubString : string.Empty);
            if (IsRecording)
            {
                // Start stopwatch and timer for recording time updates.
                _recordingStopwatch.Restart();
                UpdateRecordingTime();
                _recordingTimer.Start();
            }
            IsBusy = true;
        }
        catch (Exception ex)
        {
            await StopAsync();
            _ = _windowService.ShowMessageDialog(this, "Acquisition error!", "Failed to start acquisition: " + ex.Message, MessageDialogStyle.Affirmative, MetroDialogHelper.DefaultSettings);
        }

    }

    /// <summary>
    /// Stop acquisition/recording.
    /// </summary>
    public async Task StopAsync()
    {
        try
        {
            if (AcquisitionChannel.IsAcquiring)
                await AcquisitionChannel.StopAcquisitionAsync();

            // Stop stopwatch and timer for recording time updates.
            _recordingTimer.Stop();
            _recordingStopwatch.Stop();
            UpdateRecordingTime();

            Log.Information(IsRecording ? $"Recording stopped (duration: {RecordingTime})" : "Live view stopped"); // Log recording duration if recording was active.

            // Update UI state.
            IsBusy = false;
            IsRecording = false;
        }
        catch (Exception ex)
        {
            _ = _windowService.ShowMessageDialog(this, "Acquisition error!", "Failed to stop acquisition: " + ex.Message, MessageDialogStyle.Affirmative, MetroDialogHelper.DefaultSettings);
        }
    }

    #endregion

    #region Private/protected methods

    /// <summary>
    /// Updates the recording time from the elapsed recording duration.
    /// </summary>
    private void UpdateRecordingTime()
    {
        var elapsed = _recordingStopwatch.Elapsed;
        RecordingTime = $"{(long)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}";
    }

    /// <summary>
    /// Discover if acquisition/recording is currently possible.
    /// </summary>
    /// <returns>True if acquisition/recording is possible.</returns>
    private bool CanAcquire()
    {
        // Disable new acquisition if an existing one is actively running.
        if (IsBusy)
            return false;

        // Disable while connecting to device.
        if (AcquisitionChannel.DeviceModel.IsConnecting)
            return false;

        // Request status from PlayBackViewModel.
        var message = Messenger.Send<PlayBackStatusRequestMessage>();
        if (message.HasReceivedResponse && message.Response)
            return !message.Response;

        // Enable if device is connected.
        return AcquisitionChannel.DeviceModel.IsConnected;
    }

    /// <summary>
    /// Notify acquisition commands of changes to CanExecute properties.
    /// </summary>
    private void NotifyAcquisitionCommands()
    {
        PlayCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RecordCommand.NotifyCanExecuteChanged();
    }

    #endregion

    #region Events

    /// <summary>
    /// Eventhandler to <see cref="AcquisitionModel.AcquisitionAborted"/> events, raised in the acquisition channel.
    /// </summary>
    private async void Channel_AcquisitionAborted(object sender, AcquisitionAbortedEventArgs eventArgs)
    {
        // Stop acquisition.
        await _dispatcherService.Invoke(StopAsync);

        // Show error message.
        _dispatcherService.Invoke(() =>
        {
            _ = _windowService.ShowMessageDialog(this, "Acquisition error!", eventArgs.ErrorMessage, MessageDialogStyle.Affirmative, MetroDialogHelper.DefaultSettings);
        });

        Log.Error(eventArgs.Exception, eventArgs.ErrorMessage);
    }

    /// <summary>
    /// Eventhandler to <see cref="AcquisitionModel.AcquisitionStopped"/> events, raised in the acquisition channel.
    /// </summary>
    private async void Channel_AcquisitionStopped(object sender, EventArgs eventArgs)
    {
        // Stop acquisition.
        await _dispatcherService.Invoke(StopAsync);
    }

    /// <summary>
    /// Eventhandler to <see cref="AcquisitionModel.FrameDropped"/> events, raised in the acquisition channel.
    /// </summary>
    private void Channel_FrameDropped(object sender, BufferDroppedEventArgs eventArgs)
    {
        _ = Messenger.Send(new StatusBarLogMessage($"Frames have been lost (Total number: {eventArgs.LostBufferCount}).", LogEventLevel.Warning));
    }

    /// <summary>
    /// Eventhandler to <see cref="AcquisitionModel.RecordingAborted"/> events.
    /// </summary>
    private async void Channel_RecordingAborted(object sender, WritingAbortedEventArgs eventArgs)
    {
        // Adds thread safety (avoids multiple thread calls).
        if (_isAborting == false)
        {
            _isAborting = true;

            if (IsRecording)
                await _dispatcherService.Invoke(StopAsync);

            // Show error message to user.
            _windowService.ShowMessageDialog(this, "Recording error!", eventArgs.ErrorMessage, MessageDialogStyle.Affirmative, MetroDialogHelper.DefaultSettings);

            _isAborting = false;

            Log.Error(eventArgs.Exception, eventArgs.ErrorMessage);
        }
    }

    /// <summary>
    /// Eventhandler to PropertyChanged events in device.
    /// </summary>
    private void DeviceModel_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(DeviceModel.IsConnected))
        {
            // Enable view (acquisition buttons) if device is connected.
            IsEnabled = AcquisitionChannel.DeviceModel.IsConnected;
            NotifyAcquisitionCommands();
        }
        if (eventArgs.PropertyName == nameof(DeviceModel.IsConnecting))
        {
            // Disable view (acquisition buttons) while connecting to a new device.
            NotifyAcquisitionCommands();
        }
    }

    /// <summary>
    /// Handles exceptions that occur during image processing by aborting the operation, logging the error, and
    /// displaying an error message to the user.
    /// </summary>
    /// <remarks>This method ensures that exception handling is thread-safe and prevents multiple concurrent
    /// abort operations. It logs the exception and notifies the user with a dialog message.</remarks>
    /// <param name="sender">The source of the event that triggered the exception handler.</param>
    /// <param name="ex">The exception that was thrown during image processing.</param>
    private void ImageModel_ProcessingException(object sender, Exception ex)
    {
        // Adds thread safety (avoids multiple thread calls).
        if (_isAborting == false)
        {
            _isAborting = true;

            Log.Error(ex, "Exception thrown while processing image");

            _dispatcherService.Invoke(() =>
            {
                // Stop acquisition.
                StopCommand.Execute(null);

                // Show error message.
                _ = _windowService.ShowMessageDialog(this, "Image Processing Error!", $"Exception thrown while processing image: {ex.Message}", MessageDialogStyle.Affirmative, MetroDialogHelper.MessageDialogSettings);
            });

            _isAborting = false;
        }
    }

    /// <summary>
    /// Eventhandler to <see cref="Window.Closing"/> events.
    /// </summary>
    public void OnMainWindowClosing(object sender, System.ComponentModel.CancelEventArgs eventArgs)
    {
        // Show dialog if acquisition is currently running.
        if (IsBusy)
        {
            MessageDialogResult result = _windowService.ShowMessageDialog(this, "Exit application?", "An acquisition is actively running, close application anyway?", MessageDialogStyle.AffirmativeAndNegative, MetroDialogHelper.DefaultSettings);
            if (result == MessageDialogResult.Affirmative)
            {
                StopCommand.Execute(null);
            }
            else
            {
                eventArgs.Cancel = true;
                return;
            }
        }
    }

    protected override void Broadcast<T>(T oldValue, T newValue, string propertyName)
    {
        if (propertyName == nameof(IsBusy))
        {
            // Broadcast over "Busy" channel.
            Messenger.Send(message: new PropertyChangedMessage<T>(this, propertyName, oldValue, newValue), token: "Busy");
        }
        else
        {
            // Broadcast over default channel.
            base.Broadcast(oldValue, newValue, propertyName);
        }
    }

    protected override void OnActivated()
    {
        base.OnActivated();

        // Register as recipient for messages over the "Busy" channel.
        Messenger.Register<PropertyChangedMessage<bool>, string>(this, "Busy", BusyHandler);

        // Register as recipient for messages requesting active acquisitions to stop.
        Messenger.Register<StopAcquisitionAsyncRequestMessage>(this, (r, m) =>
        {
            // Stop acquisition.
            if (IsBusy)
                m.Reply(StopAsync());
            else m.Reply(Task.CompletedTask);
        });
    }

    /// <summary>
    /// Handler of <see cref="PropertyChangedMessage{T}"/> messages broadcasted over the "Busy" channel.
    /// </summary>
    private void BusyHandler(object recipient, PropertyChangedMessage<bool> message)
    {
        // Disable acquisition buttons in playback mode.
        if (message.PropertyName == nameof(PlayBackViewModel.IsLoaded) || message.PropertyName == nameof(PlayBackViewModel.IsLoading))
        {
            IsEnabled = message.NewValue == false;
            NotifyAcquisitionCommands();
        }
    }

    #endregion
}