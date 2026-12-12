using System;
using System.Runtime.InteropServices;
using GcLib.Utilities.Imaging;
using Microsoft.Extensions.Logging;
using VmbNET;

namespace GcLib;

public sealed partial class VimbaCam
{
    #region Fields

    /// <summary>
    /// Stores the acquisition service instance.
    /// </summary>
    private IAcquisition _acquisition;

    private const double DefaultTimestampTickFrequency = 1e9;
    private ulong _cameraTimestamp0;
    private long _pcTimestamp0;
    private double _timestampTickFrequency = DefaultTimestampTickFrequency;

    #endregion

    #region Properties

    /// <inheritdoc/>
    public override uint PayloadSize => _camera.Stream.PayloadSize;

    #endregion

    #region Public Methods

    /// <inheritdoc/>
    public override void StartAcquisition()
    {
        if (IsAcquiring)
            throw new InvalidOperationException($"Unable to start acquisition as Device {DeviceInfo.ModelName} is already acquiring!");

        // Initialize timestamp synchronization.
        _cameraTimestamp0 = 0;
        _pcTimestamp0 = 0;
        _timestampTickFrequency = GetTimestampTickFrequency();

        // Subscribe to frame received event.
        _camera.FrameReceived += OnFrameReceived;

        try
        {
            _acquisition = _camera.StartFrameAcquisition();
        }
        catch
        {
            _camera.FrameReceived -= OnFrameReceived;
            _acquisition = null;
            throw;
        }

        IsAcquiring = true;

        // Notify that acquisition has started.
        OnAcquisitionStarted();
    }

    /// <inheritdoc/>
    public override void StopAcquisition()
    {
        if (IsAcquiring == false)
            return;

        // Stop acquisition and dispose of the acquisition service.
        var acquisition = _acquisition;
        _acquisition = null;

        try
        {
            // Unsubscribe before stopping so no new frames are delivered during shutdown.
            _camera.FrameReceived -= OnFrameReceived;
            acquisition?.Stop();
        }
        finally
        {
            try
            {
                acquisition?.Dispose();
            }
            finally
            {
                IsAcquiring = false;
            }
        }

        // Notify that acquisition has stopped.
        OnAcquisitionStopped();
    }

    #endregion

    #region Private Methods

    /// <summary>
    /// Processes a received frame, validates completion status and pixel format, copies image data into a managed
    /// buffer, and raises a new-buffer notification.
    /// </summary>
    /// <remarks>If processing fails, signals a failed-buffer notification and logs a warning.</remarks>
    /// <param name="sender">Source of the frame-received event.</param>
    /// <param name="eventArgs">Event data containing the received frame.</param>
    private void OnFrameReceived(object sender, FrameReceivedEventArgs eventArgs)
    {
        try
        {
            // Get the received frame data.
            using var frame = eventArgs.Frame; // Ensure proper disposal of the frame after processing (so that frame can be filled with new data).

            // Validate frame completion status.
            if (frame.FrameStatus != IFrame.FrameStatusValue.Completed)
                throw new InvalidOperationException($"Frame {frame.Id} was not completed successfully! Frame status: {frame.FrameStatus}");

            // Validate pixel format.
            var pixelFormat = (PixelFormat)(int)frame.PixelFormat;
            if (Enum.IsDefined(pixelFormat) == false)
                throw new NotSupportedException($"Pixel format {frame.PixelFormat} is not supported!");

            const string streamID = "";
            int payloadSize = checked((int)frame.BufferSize);
            ulong timeStamp = ToPcTicks(frame.Timestamp);

            byte[] imageData = new byte[payloadSize];
            Marshal.Copy(frame.ImageData, imageData, 0, payloadSize);

            // Get LinePitch from camera if available, otherwise assume tightly packed.
            var linePitch = GetInteger("LinePitch");
            uint paddingX = CalculatePaddingX(frame.Width, pixelFormat, linePitch?.Value);

            var buffer = new GcBuffer(imageData,
                                      frame.Width,
                                      frame.Height,
                                      pixelFormat,
                                      (long)frame.Id,
                                      timeStamp,
                                      paddingX);

            OnNewBuffer(new NewBufferEventArgs(streamID,
                                               DateTime.Now,
                                               buffer));
        }
        catch (Exception ex)
        {
            // Signal that buffer processing failed.
            OnFailedBuffer();

            if (GcLibrary.Logger.IsEnabled(LogLevel.Warning))
                GcLibrary.Logger.LogWarning(ex, "Unsuccessful buffer transfer in Device: {modelName} (ID: {uniqueID})", DeviceInfo.ModelName, DeviceInfo.UniqueID);
        }
    }

    internal static uint CalculatePaddingX(uint width, PixelFormat pixelFormat, long? linePitch)
    {
        if (linePitch == null)
            return 0;

        long rowBits = checked((long)width * GenICamHelper.GetBitsPerPixel(pixelFormat));
        long minimumRowBytes = checked((rowBits + 7) / 8);
        if (linePitch.Value < minimumRowBytes)
            throw new InvalidOperationException($"Camera line pitch ({linePitch.Value} bytes) is smaller than the image row size ({minimumRowBytes} bytes) for {width} pixels in {pixelFormat} format.");

        long padding = linePitch.Value - minimumRowBytes;
        if (padding > uint.MaxValue)
            throw new InvalidOperationException($"Camera row padding ({padding} bytes) exceeds the supported maximum.");

        return (uint)padding;
    }

    private double GetTimestampTickFrequency()
    {
        var frequency = GetInteger("GevTimestampTickFrequency");
        return frequency is { Value: > 0 } ? frequency.Value : DefaultTimestampTickFrequency;
    }

    private ulong ToPcTicks(ulong cameraTimestamp)
    {
        if (cameraTimestamp == 0)
            return (ulong)DateTime.Now.Ticks;

        if (_cameraTimestamp0 == 0)
        {
            _cameraTimestamp0 = cameraTimestamp;
            _pcTimestamp0 = DateTime.Now.Ticks;
        }

        if (cameraTimestamp < _cameraTimestamp0)
            return (ulong)DateTime.Now.Ticks;

        double elapsedPcTicks = (cameraTimestamp - _cameraTimestamp0) / _timestampTickFrequency * TimeSpan.TicksPerSecond;
        double synchronizedTicks = _pcTimestamp0 + Math.Round(elapsedPcTicks);
        return (ulong)Math.Clamp(synchronizedTicks, 0d, DateTime.MaxValue.Ticks);
    }

    #endregion
}
