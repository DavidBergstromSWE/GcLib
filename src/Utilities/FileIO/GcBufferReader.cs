using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace GcLib.Utilities.FileIO;

/// <summary>
/// Reader of image buffers from file.
/// </summary>
public sealed class GcBufferReader : IDisposable
{
    #region Fields

    /// <summary>
    /// Provides a stream for a file, supporting both synchronous and asynchronous read and write operations.
    /// </summary>
    private readonly FileStream _fileStream;

    /// <summary>
    /// Size of file header (bytes).
    /// </summary>
    private readonly uint _fileHeaderSize = GcBufferWriter.FileHeaderSize;

    /// <summary>
    /// Size of image header (bytes).
    /// </summary>
    private readonly uint _imageHeaderSize = GcBufferWriter.ImageHeaderSize;

    /// <summary>
    /// Size of image buffer data (bytes).
    /// </summary>
    private readonly uint _imageBufferSize;

    /// <summary>
    /// Size of the expected image (including image header and buffer data) in bytes.
    /// </summary> 
    private readonly uint _imageSize;

    /// <summary>
    /// List of image buffer IDs.
    /// </summary>
    private readonly List<long> _frameIDList;

    /// <summary>
    /// List of image buffer timestamps.
    /// </summary>
    private readonly List<ulong> _timeStampList;

    // backing fields
    private ulong _frameIndex = 0;

    /// <summary>
    /// True if object has been disposed.
    /// </summary>
    private bool _disposed;

    #endregion

    #region Properties

    /// <summary>
    /// Size of the expected buffer data in bytes.
    /// </summary>
    public uint PayloadSize => _imageBufferSize;

    /// <summary>
    /// Total size of file in bytes.
    /// </summary>
    public ulong FileSize { get; private set; }

    /// <summary>
    /// A relative or absolute path to the opened file.
    /// </summary>
    public string FilePath { get; private set; }

    /// <summary>
    /// Zero-based index of current frame in file.
    /// </summary>
    public ulong FrameIndex
    {
        get => _frameIndex = _disposed ? 0 : (ulong)(_fileStream.Position - _fileHeaderSize) / _imageSize;

        set
        {
            if (value < FrameCount)
            {
                _frameIndex = value;
                SetFilePosition(_frameIndex);
            }
            else
            {
                throw new IndexOutOfRangeException($"Frame index out of range! {FilePath} only contain {FrameCount} image(s)!");
            }
        }
    }

    /// <summary>
    /// Number of image frames in file.
    /// </summary>
    public ulong FrameCount { get; private set; }

    /// <summary>
    /// Number of bytes at the end of the file that do not make up a complete frame (non-zero if the recording was interrupted while writing). These bytes are ignored.
    /// </summary>
    public ulong TruncatedBytes { get; private set; }

    /// <summary>
    /// True if the file ends with an incomplete frame, which is ignored (only the <see cref="FrameCount"/> complete frames are accessible).
    /// </summary>
    public bool IsTruncated => TruncatedBytes > 0;

    /// <summary>
    /// Calculated frame rate (in Hz) of image sequence in file.
    /// </summary>
    public double FrameRate { get; private set; }

    /// <summary>
    /// True if reader has been disposed (and is unuseable). Instantiate new object to read new data.
    /// </summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// True if reader is opened and ready for reading buffers.
    /// </summary>
    public bool IsOpen { get; private set; }

    #endregion

    #region Constructors

    /// <summary>
    /// Instantiates a new reader of buffers from specified file. The reader needs to be opened using <see cref="OpenAsync(IProgress{double}, CancellationToken)"/> to start accessing the buffers.
    /// </summary>
    /// <param name="filePath">A relative or absolute path to the file.</param>
    /// <exception cref="FileNotFoundException"></exception>
    /// <exception cref="IOException"/>
    public GcBufferReader(string filePath)
    {
        // Try to open file.
        _fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);

        try
        {
            FilePath = filePath;

            // Retrieve file size.
            FileSize = (ulong)_fileStream.Length;

            // Read file header.
            if (_fileHeaderSize > _fileStream.Length)
                throw new IOException("Could not read file header!");
            byte[] fileHeader = new byte[_fileHeaderSize];
            _fileStream.ReadExactly(fileHeader);

            // Read image header of first frame.
            if (_imageHeaderSize > _fileStream.Length - _fileStream.Position)
                throw new IOException("Could not read image header!");
            byte[] imageHeader = new byte[_imageHeaderSize];
            _fileStream.ReadExactly(imageHeader);

            // Retrieve expected buffer and image sizes (using the same calculation as the writer).
            try
            {
                long imageBufferSize = GcBufferWriter.GetImageDataSize(GetWidth(imageHeader), GetHeight(imageHeader), GetPixelFormat(imageHeader));
                if (imageBufferSize > int.MaxValue - _imageHeaderSize)
                    throw new IOException("File corrupt?");
                _imageBufferSize = (uint)imageBufferSize;
            }
            catch (Exception)
            {
                throw new IOException("File corrupt?");
            }

            _imageSize = _imageBufferSize + _imageHeaderSize;

            // A recording that was interrupted (e.g., by a crash or a full disk) can end with a partial frame. Only complete frames are accessible.
            long dataSize = _fileStream.Length - _fileHeaderSize;
            if (dataSize < _imageSize)
                throw new IOException("File does not contain a complete frame!");

            FrameCount = (ulong)(dataSize / _imageSize);
            TruncatedBytes = (ulong)(dataSize % _imageSize);

            if (TruncatedBytes > 0 && GcLibrary.Logger.IsEnabled(LogLevel.Warning))
                GcLibrary.Logger.LogWarning("{filePath} ends with an incomplete frame ({bytes} bytes), which is ignored. {frameCount} complete frame(s) can be read.", filePath, TruncatedBytes, FrameCount);

            _frameIDList = [];
            _timeStampList = [];
        }
        catch
        {
            _fileStream.Dispose();
            throw;
        }
    }

    #endregion

    #region IDisposable

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;

        _frameIDList.Clear();
        _timeStampList.Clear();

        IsOpen = false;

        // Close and dispose filestream.
        _fileStream.Dispose();

        _disposed = true;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Opens reader, after which is ready for accessing buffers.
    /// </summary>
    /// <param name="progress">Provides an optional progress report of the task.</param>
    /// <param name="token">Provides an optional way of canceling the task.</param>
    /// <returns></returns>
    /// <exception cref="ObjectDisposedException"></exception>
    /// <exception cref="IOException"></exception>
    /// <exception cref="OperationCanceledException"></exception>
    public async Task OpenAsync(IProgress<double> progress = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Reader is not usable until opening has completed (also when reopening).
        IsOpen = false;

        // Initialize lists of image FrameID and Timestamp.
        await ReadAllBuffersAsync(progress, token);

        // Validate frame count (the constructor guarantees at least one complete frame).
        if (FrameCount != (ulong)_frameIDList.Count)
            throw new IOException("File corrupt?");

        // Estimate frame rate.
        FrameRate = CalculateFrameRate(_timeStampList);

        // Reset position of file to first frame.
        FrameIndex = 0;

        IsOpen = true;
    }

    /// <summary>
    /// Returns timestamp of image with specified frame index.
    /// </summary>
    /// <param name="frameIndex">Zero-based frame index.</param>
    /// <returns>Timestamp (in PC ticks).</returns>
    /// <exception cref="ObjectDisposedException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    /// <exception cref="IndexOutOfRangeException"></exception>
    public ulong GetTimeStamp(ulong frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsOpen == false)
            throw new InvalidOperationException("The reader needs to be opened before accessing it!");

        return frameIndex <= FrameCount - 1
            ? _timeStampList[(int)frameIndex]
            : throw new IndexOutOfRangeException($"The zero-based frame index is out of range! File contains {FrameCount} images.");
    }

    /// <summary>
    /// Read image from file with specified frame index.
    /// </summary>
    /// <param name="buffer">Buffer read or null if operation was unsuccessful.</param>
    /// <param name="frameIndex">Zero-based frame index.</param>
    /// <returns>True if grab was successful.</returns>
    /// <exception cref="ObjectDisposedException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    public bool ReadImage(out GcBuffer buffer, ulong frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsOpen == false)
            throw new InvalidOperationException("The reader needs to be opened before accessing it!");

        // Initialize output.
        buffer = null;

        // Try to set file position to frame index.
        try
        {
            SetFilePosition(frameIndex);
        }
        catch (IndexOutOfRangeException)
        {
            // Return false at exception.
            return false;
        }

        // Read image buffer data.
        byte[] imageData = new byte[_imageSize];
        _fileStream.ReadExactly(imageData);

        // Convert to GcBuffer.
        buffer = ToGcBuffer(imageData);

        return buffer != null;
    }

    /// <summary>
    /// Read next image from file.
    /// </summary>
    /// <param name="buffer">Buffer read or null if operation was unsuccessful.</param>
    /// <returns>True if grab was successful.</returns>
    /// <exception cref="ObjectDisposedException"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    public bool ReadImage(out GcBuffer buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsOpen == false)
            throw new InvalidOperationException("The reader needs to be opened before accessing it!");

        // Initialize output.
        buffer = null;

        // Check end-of-file.
        if (_imageSize > _fileStream.Length - _fileStream.Position)
            return false;

        // Read next image buffer data.
        byte[] imageData = new byte[_imageSize];
        _fileStream.ReadExactly(imageData);

        // Convert to GcBuffer.
        buffer = ToGcBuffer(imageData);

        return true;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Returns frame ID of image from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Frame ID.</returns>
    private static long GetFrameID(Span<byte> imageHeader)
    {
        return BitConverter.ToInt64(imageHeader[..sizeof(long)]);
    }

    /// <summary>
    /// Returns timestamp of image from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Timestamp.</returns>
    private static ulong GetTimeStamp(ReadOnlySpan<byte> imageHeader)
    {
        return BitConverter.ToUInt64(imageHeader.Slice(sizeof(ulong), sizeof(ulong)));
    }

    /// <summary>
    /// Returns width of image from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Width (number of pixels).</returns>
    private static uint GetWidth(ReadOnlySpan<byte> imageHeader)
    {
        return BitConverter.ToUInt32(imageHeader.Slice(sizeof(ulong) + sizeof(ulong), sizeof(uint)));
    }

    /// <summary>
    /// Returns height of image from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Height (number of pixels).</returns>
    private static uint GetHeight(ReadOnlySpan<byte> imageHeader)
    {
        return BitConverter.ToUInt32(imageHeader.Slice(sizeof(ulong) + sizeof(ulong) + sizeof(int), sizeof(uint)));
    }

    /// <summary>
    /// Returns pixel format of image from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Pixel format.</returns>
    private static PixelFormat GetPixelFormat(ReadOnlySpan<byte> imageHeader)
    {
        return (PixelFormat)BitConverter.ToInt32(imageHeader.Slice(sizeof(ulong) + sizeof(ulong) + sizeof(int) + sizeof(int), sizeof(int)));
    }

    /// <summary>
    /// Returns maximum possible (saturation) pixel value from image header.
    /// </summary>
    /// <param name="imageHeader">Image header data.</param>
    /// <returns>Pixel dynamic range maximum.</returns>
    private static uint GetDynamicRangeMax(ReadOnlySpan<byte> imageHeader)
    {
        return BitConverter.ToUInt32(imageHeader.Slice(sizeof(ulong) + sizeof(ulong) + sizeof(int) + sizeof(int) + sizeof(int), sizeof(uint)));
    }

    /// <summary>
    /// Reads all buffers in the file and initializes lists of buffer metadata contained.
    /// </summary>
    /// <param name="progress">Provider of progress updates.</param>
    /// <param name="token">Token for notifying cancellations.</param>
    /// <returns>(awaitable) <see cref="Task"/>.</returns>
    /// <exception cref="IOException"></exception>
    /// <exception cref="OperationCanceledException"></exception>
    private async Task ReadAllBuffersAsync(IProgress<double> progress, CancellationToken token = default)
    {
        // Start from scratch, so that reopening (or retrying after a cancellation) does not duplicate entries.
        _frameIDList.Clear();
        _timeStampList.Clear();

        // Set position of filestream after fileheader.
        _fileStream.Seek(_fileHeaderSize, SeekOrigin.Begin);

        // Allocate space for image and image header.
        var imagesBytes = new byte[_imageHeaderSize + _imageBufferSize];
        byte[] imageHeaderBytes = new byte[_imageHeaderSize];

        // Initialize buffer counter.
        int bufferCounter = 0;

        // Step through filestream until end-of-file (ReadAtLeastAsync fills the buffer unless end-of-file is reached).
        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (await _fileStream.ReadAtLeastAsync(imagesBytes, imagesBytes.Length, throwOnEndOfStream: false, token) != imagesBytes.Length)
                break;
            // Simulates a slow reading (comment out in production code!).
            //Thread.Sleep(30);

            // Read image header.
            Buffer.BlockCopy(imagesBytes, 0, imageHeaderBytes, 0, imageHeaderBytes.Length);

            // Extract frame ID and timestamp from header.
            _frameIDList.Add(GetFrameID(imageHeaderBytes));
            _timeStampList.Add(GetTimeStamp(imageHeaderBytes));

            token.ThrowIfCancellationRequested();

            // Report progress using throttling.
            if (bufferCounter++ == 10)
            {
                progress?.Report((double)_fileStream.Position / _fileStream.Length);
                bufferCounter = 0;
            }
        }

        // A partial trailing frame (an interrupted recording) is ignored (see TruncatedBytes).
        progress?.Report(1.0);
    }

    /// <summary>
    /// Returns a calculated frame rate (in frames per second), estimated from a list of timestamps.
    /// </summary>
    /// <param name="timeStamps">List of timestamps.</param>
    /// <returns>Estimated frame rate (or 0 if sequence only contains one image or the last timestamp is not greater than the first).</returns>
    private static double CalculateFrameRate(List<ulong> timeStamps)
    {
        double elapsedTicks = (double)timeStamps[^1] - timeStamps[0];
        return FrameRateCalculator.Calculate(elapsedTicks, timeStamps.Count - 1, TimeSpan.TicksPerSecond);
    }

    /// <summary>
    /// Converts image buffer data to <see cref="GcBuffer"/> object.
    /// </summary>
    /// <param name="buffer">Image buffer.</param>
    /// <returns><see cref="GcBuffer"/> object with image and chunkdata.</returns>
    private GcBuffer ToGcBuffer(byte[] buffer)
    {
        // Retrieve image header.
        Span<byte> imageHeader = new(buffer, 0, (int)_imageHeaderSize);

        // Read chunk data from header.
        long frameID = GetFrameID(imageHeader);
        ulong timeStamp = GetTimeStamp(imageHeader);
        uint width = GetWidth(imageHeader);
        uint height = GetHeight(imageHeader);
        PixelFormat pixelFormat = GetPixelFormat(imageHeader);

        // Copy image buffer data.
        byte[] imageData = new byte[_imageBufferSize];
        Buffer.BlockCopy(buffer, imageHeader.Length, imageData, 0, imageData.Length);

        // Convert to new GcBuffer object.
        return new GcBuffer(imageData: imageData,
                            width: width,
                            height: height,
                            pixelFormat: pixelFormat,
                            frameID: frameID,
                            timeStamp: timeStamp);
    }

    /// <summary>
    /// Gets file position of specific frame index.
    /// </summary>
    /// <param name="frameIndex">Zero-based frame index.</param>
    /// <returns>File position in bytes.</returns>
    /// <exception cref="IndexOutOfRangeException"></exception>
    private long GetFilePosition(ulong frameIndex)
    {
        return frameIndex < FrameCount
            ? (long)(_fileHeaderSize + (frameIndex * _imageSize))
            : throw new IndexOutOfRangeException($"Frame index {frameIndex} is out of range (must be less than {FrameCount})!");
    }

    /// <summary>
    /// Sets file position to specific frame index.
    /// </summary>
    /// <param name="frameIndex">Zero-based frame index.</param>
    /// <exception cref="IndexOutOfRangeException"></exception>
    private void SetFilePosition(ulong frameIndex)
    {
        _ = frameIndex < FrameCount
            ? _fileStream.Seek(GetFilePosition(frameIndex), SeekOrigin.Begin)
            : throw new IndexOutOfRangeException($"Frame index {frameIndex} is out of range (must be less than {FrameCount})!");
    }

    #endregion
}