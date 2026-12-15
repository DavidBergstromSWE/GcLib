using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GcLib.Utilities.FileIO;
using GcLib.Utilities.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GcLib.UnitTests.Utilities;

[TestClass]
[DoNotParallelize]
public class VideoWriterTests
{
    #region Fields

    private readonly string _path = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), @"output.mp4");
    private VideoWriter _writer;

    private event EventHandler<BufferTransferredEventArgs> BufferTransferred;

    #endregion

    #region TestConfiguration

    [TestInitialize]
    public void TestInitialize()
    {
        _writer = new VideoWriter(_path);

        BufferTransferred += _writer.OnBufferTransferred;
    }

    [TestCleanup]
    public void TestCleanup()
    {
        if (_writer != null)
            BufferTransferred -= _writer.OnBufferTransferred;

        if (_writer != null && _writer.IsDisposed == false)
            _writer.Dispose();

        if (File.Exists(_path))
            File.Delete(_path);
    }

    #endregion

    #region Tests

    #region Constructor

    [TestMethod]
    public void VideoWriter_ValidateInitialization()
    {
        // Assert
        Assert.IsNotNull(_writer);
        Assert.AreEqual(0, _writer.BuffersQueued);
        Assert.AreEqual(0, _writer.FramesWritten);
        Assert.IsFalse(_writer.IsWriting);
        Assert.IsFalse(_writer.IsDisposed);
        Assert.AreEqual(_path, _writer.FilePath);
        Assert.AreEqual(0, _writer.FPS);
    }

    #endregion

    #region Start

    [TestMethod]
    public void Start_IsNotWriting_IsWriting()
    {
        // Act
        _writer.Start();

        // Assert
        Assert.IsTrue(_writer.IsWriting);
    }

    [TestMethod]
    public void Start_IsWriting_ThrowsInvalidOperationException()
    {
        // Arrange
        _writer.Start();

        // Act/Assert
        Assert.Throws<InvalidOperationException>(_writer.Start);
    }

    [TestMethod]
    public void Start_IsDisposed_ThrowsObjectDisposedException()
    {
        // Arrange
        _writer.Dispose();

        // Act/Assert
        Assert.Throws<ObjectDisposedException>(_writer.Start);
    }

    [TestMethod]
    public void Start_OnBufferTransferred_BuffersAreQueued()
    {
        // Arrange
        _writer.Start();

        // Act
        int numBuffers = 10;
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i)));

        // Assert
        Assert.AreEqual(numBuffers, _writer.BuffersQueued);
    }

    [TestMethod]
    public async Task Start_OnBufferTransferred_BuffersAreWritten()
    {
        // Arrange
        _writer.Start();

        // Act
        int numBuffers = 40;
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i)));

        await _writer.StopAsync();

        // Assert
        Assert.AreEqual(numBuffers, _writer.FramesWritten);
        Assert.IsTrue(File.Exists(_path));
    }

    #endregion

    #region Stop

    [TestMethod]
    public async Task StopAsync_IsWriting_IsNotWriting()
    {
        // Arrange
        _writer.Start();

        // Act
        await _writer.StopAsync();

        // Assert
        Assert.IsFalse(_writer.IsWriting);
    }

    [TestMethod]
    public async Task StopAsync_IsNotWriting_IsNotWriting()
    {
        // Act
        await _writer.StopAsync();

        // Assert
        Assert.IsFalse(_writer.IsWriting);
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(30)]
    [DataRow(60)]
    public async Task StopAsync_AllQueuedBuffersAreWritten(int numBuffers)
    {
        // Arrange
        _writer.Start();
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i)));

        // Act
        await _writer.StopAsync();

        // Assert
        Assert.AreEqual(numBuffers, _writer.FramesWritten);
        Assert.AreEqual(0, _writer.BuffersQueued);
        Assert.IsFalse(_writer.IsWriting);
        Assert.IsTrue(File.Exists(_path));
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(30)]
    public async Task StopAsync_FPS_ValidateAverage(int numBuffers)
    {
        // Arrange
        _writer.Start();
        using var timer = new System.Timers.Timer(1 / 30.0 * 1000) { AutoReset = true };
        var transferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var i = 0;
        timer.Elapsed += (_, _) =>
        {
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(++i)));
            if (i >= numBuffers)
                transferred.TrySetResult();
        };
        timer.Start();

        // Act
        await transferred.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        timer.Stop();
        await _writer.StopAsync();

        // Assert
        Assert.IsLessThan(35, _writer.FPS);
        Assert.IsGreaterThan(25, _writer.FPS);
    }

    [TestMethod]
    [DataRow(VideoWriter.CODEC.MJPEG)]
    [DataRow(VideoWriter.CODEC.X264)]
    //[DataRow(VideoWriter.CODEC.H265)]
    public async Task StopAsync_CodecIsSupported_BuffersAreWritten(VideoWriter.CODEC codec)
    {
        // Arrange
        var writer = new VideoWriter(_path, 30, codec);
        BufferTransferred += writer.OnBufferTransferred;
        writer.Start();
        int numBuffers = 30;
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i)));

        // Act
        await writer.StopAsync();

        // Assert
        Assert.AreEqual(numBuffers, writer.FramesWritten);
        Assert.IsTrue(File.Exists(_path));

        BufferTransferred -= writer.OnBufferTransferred;
        writer.Dispose();
    }

    [TestMethod]
    [DataRow(PixelFormat.Mono8)]
    [DataRow(PixelFormat.RGB8)]
    [DataRow(PixelFormat.BGR8)]
    public async Task StopAsync_PixelFormatIsSupported_BuffersAreWritten(PixelFormat pixelFormat)
    {
        // Arrange
        var writer = new VideoWriter(_path, 30);
        BufferTransferred += writer.OnBufferTransferred;
        writer.Start();
        int numBuffers = 30;
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i, 640, 320, pixelFormat)));

        // Act
        await writer.StopAsync();

        // Assert
        Assert.AreEqual(numBuffers, writer.FramesWritten);
        Assert.IsTrue(File.Exists(_path));

        BufferTransferred -= writer.OnBufferTransferred;
        writer.Dispose();
    }

    [TestMethod]
    [DataRow(PixelFormat.Mono10)]
    [DataRow(PixelFormat.RGB12)]
    [DataRow(PixelFormat.BGR16)]
    public async Task StopAsync_PixelFormatIsNotSupported_WritingAbortedIsRaised(PixelFormat pixelFormat)
    {
        // Arrange
        var writer = new VideoWriter(_path, 30);
        BufferTransferred += writer.OnBufferTransferred;
        var aborted = new TaskCompletionSource<WritingAbortedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.WritingAborted += (s, e) => aborted.TrySetResult(e);
        writer.Start();
        int numBuffers = 30;
        for (int i = 0; i < numBuffers; i++)
            BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(i, 640, 320, pixelFormat)));

        // Act
        await writer.StopAsync();

        // Assert (the event is raised asynchronously on a thread-pool thread).
        _ = await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(0, writer.FramesWritten);
        Assert.IsFalse(File.Exists(_path));

        BufferTransferred -= writer.OnBufferTransferred;
        writer.Dispose();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WritingAborted_HandlerStopsWriter_DoesNotDeadlock(bool stopOnAnotherThread)
    {
        // Arrange
        var writer = new VideoWriter(_path, 30);
        BufferTransferred += writer.OnBufferTransferred;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.WritingAborted += (s, e) =>
        {
            try
            {
                if (stopOnAnotherThread)
                    Task.Run(() => writer.StopAsync(), TestContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken).GetAwaiter().GetResult();
                else
                    writer.StopAsync().Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken);

                completed.TrySetResult();
            }
            catch (Exception ex)
            {
                completed.TrySetException(ex);
            }
        };
        writer.Start();

        // Act (an unsupported pixel format aborts writing on the recording thread).
        BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(0, 640, 320, PixelFormat.Mono10)));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);

        // Assert
        Assert.IsFalse(writer.IsWriting);

        BufferTransferred -= writer.OnBufferTransferred;
        writer.Dispose();
    }

    [TestMethod]
    public async Task WritingAborted_HandlerThrows_DoesNotCrash()
    {
        // Arrange
        var writer = new VideoWriter(_path, 30);
        BufferTransferred += writer.OnBufferTransferred;
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.WritingAborted += (s, e) =>
        {
            raised.TrySetResult();
            throw new InvalidOperationException("Handler failure.");
        };
        writer.Start();

        // Act
        BufferTransferred.Invoke(this, new BufferTransferredEventArgs(GetBuffer(0, 640, 320, PixelFormat.Mono10)));
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        await writer.StopAsync();

        // Assert
        Assert.IsFalse(writer.IsWriting);

        BufferTransferred -= writer.OnBufferTransferred;
        writer.Dispose();
    }

    #endregion

    #region IDisposable

    [TestMethod]
    public void Dispose_IsNotWriting_IsDisposed()
    {
        // Act
        _writer.Dispose();

        // Assert
        Assert.IsTrue(_writer.IsDisposed);
        Assert.AreEqual(0, _writer.BuffersQueued);
    }

    [TestMethod]
    public void Dispose_IsWriting_IsNotWritingAndIsDisposed()
    {
        // Arrange
        _writer.Start();

        // Act
        _writer.Dispose();

        // Assert
        Assert.IsFalse(_writer.IsWriting);
        Assert.IsTrue(_writer.IsDisposed);
        Assert.AreEqual(0, _writer.BuffersQueued);
    }

    [TestMethod]
    public void Dispose_IsWritingOnThreadWithSynchronizationContext_DoesNotDeadlock()
    {
        // Arrange (a context that never runs posted continuations, similar to a blocked UI thread).
        _writer.Start();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverPumpedSynchronizationContext());
            _writer.Dispose();
        })
        { IsBackground = true };

        // Act
        thread.Start();

        // Assert
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(5)), "Dispose did not complete (deadlock).");
        Assert.IsTrue(_writer.IsDisposed);
    }

    #endregion

    #endregion

    #region Private methods

    private sealed class NeverPumpedSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object state) { }
    }

    private static GcBuffer GetBuffer(int n = 42, uint width = 320, uint height = 240, PixelFormat pixelFormat = PixelFormat.Mono8)
    {
        byte[] data = TestPatternGenerator.CreateImage(width: width,
                                                       height: height,
                                                       pixelFormat: pixelFormat,
                                                       testPattern: TestPattern.GrayHorizontalRamp,
                                                       frameNumber: 42);

        return new GcBuffer(imageData: data, width: width, height: height, pixelFormat: pixelFormat, frameID: n, timeStamp: (ulong)DateTime.Now.Ticks);
    }

    public TestContext TestContext { get; set; }

    #endregion
}
