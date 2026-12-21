using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GcLib.UnitTests.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace GcLib.UnitTests.Modules;

/// <summary>
/// Provides unit tests for acquisition event handling, stream coordination, exception behavior, reentrant operations,
/// and concurrent device shutdown.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GcDeviceAcquisitionEventsTests
{
    /// <summary>
    /// Verifies that acquisition events run in order after the acquisition lock is released.
    /// </summary>
    /// <remarks>Tests both start and stop scenarios and verifies that the started, aborted, and stopped
    /// events are delivered on the calling thread in sequence.</remarks>
    /// <param name="stopping">Whether to initiate the coordinated acquisition through the stopping path.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CoordinatedAcquisition_EventsRunInOrderAfterLockIsReleased(bool stopping)
    {
        // Arrange a device and coordinator with acquisition event handlers that record notifications and verify that the acquisition lock is not held by the current thread.
        var device = CreateDevice();
        var coordinator = (IStreamCoordinator)device.Object;
        var notifications = new List<string>();
        int callingThread = Environment.CurrentManagedThreadId;
        var abortedArgs = new AcquisitionAbortedEventArgs("Test abort");
        device.Object.AcquisitionStarted += (_, _) => Record("Started");
        device.Object.AcquisitionStopped += (_, _) => Record("Stopped");
        device.Object.AcquisitionAborted += (_, args) =>
        {
            Assert.AreSame(abortedArgs, args);
            Record("Aborted");
        };

        /// <summary>
        /// Records an acquisition event notification and verifies that the acquisition lock is not held by the current thread.
        /// </summary>
        /// <param name="notification">The acquisition event notification to record.</param>
        void Record(string notification)
        {
            Assert.IsFalse(GetAcquisitionLock(device.Object).IsHeldByCurrentThread);
            Assert.AreEqual(callingThread, Environment.CurrentManagedThreadId);
            notifications.Add(notification);
        }

        /// <summary>
        /// Raises acquisition events on the device.
        /// </summary>
        void RaiseEvents()
        {
            Raise(device.Object, "OnAcquisitionStarted");
            Raise(device.Object, "OnAcquisitionAborted", abortedArgs);
            Raise(device.Object, "OnAcquisitionStopped");
            Assert.IsEmpty(notifications);
        }

        // Arrange the coordinator to start and stop the stream, raising acquisition events in the appropriate order based on whether the stopping path is tested.
        if (stopping)
        {
            coordinator.StartStream("Stream");
            device.Setup(d => d.StopAcquisition()).Callback(RaiseEvents);
            coordinator.StopStream("Stream");
        }
        else
        {
            device.Setup(d => d.StartAcquisition()).Callback(RaiseEvents);
            coordinator.StartStream("Stream");
            coordinator.StopStream("Stream");
        }

        // Assert that the acquisition events were raised in order after the acquisition lock was released.
        Assert.AreSequenceEqual(new[] { "Started", "Aborted", "Stopped" }, notifications);
        coordinator.StopStream("Stream");
        Assert.HasCount(3, notifications);
    }

    /// <summary>
    /// Verifies that a failed stream start discards queued acquisition events and releases the stream slot.
    /// </summary>
    [TestMethod]
    public void StartFailure_DiscardsQueuedEventsAndReleasesStreamSlot()
    {
        // Arrange a device and coordinator with acquisition event handlers that increment a notification counter.
        var device = CreateDevice();
        var coordinator = (IStreamCoordinator)device.Object;
        int notifications = 0;
        device.Object.AcquisitionStarted += (_, _) => notifications++;
        device.Object.AcquisitionStopped += (_, _) => notifications++;
        device.Object.AcquisitionAborted += (_, _) => notifications++;
        var failure = new InvalidOperationException("Start failed");
        device.Setup(d => d.StartAcquisition()).Callback(() =>
        {
            Raise(device.Object, "OnAcquisitionStarted");
            Raise(device.Object, "OnAcquisitionAborted", new AcquisitionAbortedEventArgs("Aborted"));
            Raise(device.Object, "OnAcquisitionStopped");
            throw failure;
        });

        // Assert that starting the first stream fails and discards queued acquisition events, then verify that a second stream can start and stop successfully.
        Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => coordinator.StartStream("First")));
        Assert.AreEqual(0, notifications);

        // Start a second stream and verify that acquisition events are raised successfully.
        device.Setup(d => d.StartAcquisition()).Callback(() => Raise(device.Object, "OnAcquisitionStarted"));
        coordinator.StartStream("Second");
        coordinator.StopStream("Second");
        Assert.AreEqual(1, notifications);
    }

    /// <summary>
    /// Verifies that remaining acquisition events are raised after a subscriber throws and that the stream queue is
    /// detached.
    /// </summary>
    [TestMethod]
    public void SubscriberThrows_RemainingEventsAreRaisedAndQueueIsDetached()
    {
        // Arrange a device and coordinator with acquisition event handlers that record notifications and throw an exception on the acquisition started event.
        var device = CreateDevice();
        var coordinator = (IStreamCoordinator)device.Object;
        var notifications = new List<string>();
        var failure = new InvalidOperationException("Subscriber failed");
        device.Object.AcquisitionStarted += (_, _) =>
        {
            notifications.Add("Started");
            throw failure;
        };
        device.Object.AcquisitionStopped += (_, _) => notifications.Add("Stopped");
        device.Object.AcquisitionAborted += (_, _) => notifications.Add("Aborted");
        device.Setup(d => d.StartAcquisition()).Callback(() =>
        {
            Raise(device.Object, "OnAcquisitionStarted");
            Raise(device.Object, "OnAcquisitionAborted", new AcquisitionAbortedEventArgs("Aborted"));
            Raise(device.Object, "OnAcquisitionStopped");
        });

        // Assert that starting the stream throws the subscriber exception and that remaining acquisition events are raised in order after the acquisition lock is released.
        Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => coordinator.StartStream("Stream")));
        Assert.AreSequenceEqual(new[] { "Started", "Aborted", "Stopped" }, notifications);
        coordinator.StopStream("Stream");
        Assert.HasCount(3, notifications);
    }

    /// <summary>
    /// Verifies that stopping on failure flushes acquisition events and preserves both operation and subscriber
    /// exceptions.
    /// </summary>
    [TestMethod]
    public void StopFailure_FlushesEventsAndPreservesOperationAndSubscriberExceptions()
    {
        // Arrange a device and coordinator with acquisition event handlers that increment notification counters and throw an exception on the acquisition stopped event.
        var device = CreateDevice();
        var coordinator = (IStreamCoordinator)device.Object;
        var operationFailure = new InvalidOperationException("Stop failed");
        var subscriberFailure = new ArgumentException("Subscriber failed");
        int notifications = 0;
        int abortedNotifications = 0;
        device.Object.AcquisitionStopped += (_, _) =>
        {
            Assert.IsFalse(GetAcquisitionLock(device.Object).IsHeldByCurrentThread);
            notifications++;
            throw subscriberFailure;
        };
        device.Object.AcquisitionAborted += (_, _) => abortedNotifications++;
        device.Setup(d => d.StopAcquisition()).Callback(() =>
        {
            Raise(device.Object, "OnAcquisitionStopped");
            Raise(device.Object, "OnAcquisitionAborted", new AcquisitionAbortedEventArgs("Stop aborted"));
            throw operationFailure;
        });
        coordinator.StartStream("Stream");

        // Assert that stopping the stream throws an aggregate exception containing both the operation and subscriber exceptions, and that acquisition events are raised in order after the acquisition lock is released.
        var exception = Assert.Throws<AggregateException>(() => coordinator.StopStream("Stream"));

        // Assert that the aggregate exception contains both the operation and subscriber exceptions, and that acquisition events are raised in order after the acquisition lock is released.
        Assert.AreSequenceEqual(new Exception[] { operationFailure, subscriberFailure }, exception.InnerExceptions);
        Assert.AreEqual(1, notifications);
        Assert.AreEqual(1, abortedNotifications);
        coordinator.StopStream("Stream");
        Assert.AreEqual(1, notifications);
        coordinator.StartStream("AnotherStream");
        device.Setup(d => d.StopAcquisition()).Callback(() => { });
        coordinator.StopStream("AnotherStream");
    }

    /// <summary>
    /// Verifies that a worker-thread acquisition-aborted event is raised immediately while the stream coordinator owns
    /// the lock.
    /// </summary>
    [TestMethod]
    public void WorkerThreadEvent_IsRaisedImmediatelyWhileCoordinatorOwnsLock()
    {
        // Arrange a device and coordinator with an acquisition-aborted event handler that increments a notification counter and verifies that the event is raised on a worker thread.
        var device = CreateDevice();
        var coordinator = (IStreamCoordinator)device.Object;
        int notifications = 0;
        int callingThread = Environment.CurrentManagedThreadId;
        device.Object.AcquisitionAborted += (_, _) =>
        {
            Assert.AreNotEqual(callingThread, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref notifications);
        };
        device.Setup(d => d.StartAcquisition()).Callback(() =>
        {
            Task.Run(() => Raise(device.Object, "OnAcquisitionAborted", new AcquisitionAbortedEventArgs("Worker abort")))
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert.AreEqual(1, notifications);
        });

        // Assert that starting and stopping the stream raises the acquisition-aborted event immediately while the coordinator owns the lock.
        coordinator.StartStream("Stream");
        coordinator.StopStream("Stream");
        Assert.AreEqual(1, notifications);
    }

    /// <summary>
    /// Verifies that starting a nested device stream does not flush acquisition events from outer devices.
    /// </summary>
    /// <remarks>The test ensures inner acquisition notifications remain queued until the outer stream
    /// callback completes.</remarks>
    [TestMethod]
    public void NestedDeviceOperation_DoesNotFlushOuterDevicesEvents()
    {
        // Arrange two devices and coordinators with acquisition event handlers that increment notification counters and verify that the acquisition lock is not held by the current thread.
        var outer = CreateDevice();
        var inner = CreateDevice();
        var outerCoordinator = (IStreamCoordinator)outer.Object;
        var innerCoordinator = (IStreamCoordinator)inner.Object;
        int outerNotifications = 0;
        int innerNotifications = 0;
        outer.Object.AcquisitionStarted += (_, _) =>
        {
            Assert.IsFalse(GetAcquisitionLock(outer.Object).IsHeldByCurrentThread);
            outerNotifications++;
        };
        inner.Object.AcquisitionStarted += (_, _) =>
        {
            Assert.IsFalse(GetAcquisitionLock(inner.Object).IsHeldByCurrentThread);
            Assert.AreEqual(0, outerNotifications);
            innerNotifications++;
        };
        inner.Setup(d => d.StartAcquisition()).Callback(() => Raise(inner.Object, "OnAcquisitionStarted"));
        outer.Setup(d => d.StartAcquisition()).Callback(() =>
        {
            Raise(outer.Object, "OnAcquisitionStarted");
            innerCoordinator.StartStream("Inner");
            Assert.AreEqual(0, outerNotifications);
            Assert.AreEqual(1, innerNotifications);
        });

        // Assert that starting the outer stream raises the inner acquisition event while the outer coordinator owns the lock, and that the outer acquisition event is raised after the outer callback completes.
        outerCoordinator.StartStream("Outer");
        Assert.AreEqual(1, outerNotifications);
        outerCoordinator.StopStream("Outer");
        innerCoordinator.StopStream("Inner");
    }

    /// <summary>
    /// Verifies that reentrant stream operations return early and leave acquisition events until the outermost
    /// operation completes.
    /// </summary>
    [TestMethod]
    public void ReentrantCoordinatorEarlyReturns_LeaveEventsForOutermostOperation()
    {
        // Arrange a device and coordinator with acquisition event handlers that increment a notification counter and verify that the acquisition lock is not held by the current thread.
        var device = CreateDevice();
        device.SetupGet(d => d.MaxConcurrentStreams).Returns(2);
        var coordinator = (IStreamCoordinator)device.Object;
        int notifications = 0;
        device.Object.AcquisitionStarted += (_, _) =>
        {
            Assert.IsFalse(GetAcquisitionLock(device.Object).IsHeldByCurrentThread);
            notifications++;
        };
        device.Setup(d => d.StartAcquisition()).Callback(() =>
        {
            Raise(device.Object, "OnAcquisitionStarted");
            coordinator.StartStream("Nested");
            coordinator.StopStream("Missing");
            coordinator.StopStream("Nested");
            Assert.AreEqual(0, notifications);
        });

        // Assert that starting and stopping the outer stream raises the acquisition event after the outer callback completes, and that reentrant operations return early without raising additional events.
        coordinator.StartStream("Outer");
        coordinator.StopStream("Outer");
        Assert.AreEqual(1, notifications);
        device.Verify(d => d.StartAcquisition(), Times.Once);
        device.Verify(d => d.StopAcquisition(), Times.Once);
    }

    /// <summary>
    /// Verifies that starting a duplicate stream does not stop an existing acquisition.
    /// </summary>
    [TestMethod]
    public void DuplicateStreamStart_DoesNotStopExistingAcquisition()
    {
        // Arrange a virtual device and two streams with the same stream ID, and subscribe to the acquisition-stopped event to count how many times it is raised.
        var device = new VirtualCam();
        var original = device.OpenDataStream("SharedStream");
        var duplicate = new GcDataStream(device, original.StreamID);
        int stopped = 0;
        device.AcquisitionStopped += (_, _) => stopped++;
        try
        {
            // Act
            original.Start();

            // Assert that starting the duplicate stream throws an exception.
            var exception = Assert.Throws<InvalidOperationException>(() => duplicate.Start());

            // Assert that the exception message indicates that the stream is already acquiring, and that the original stream is still streaming while the duplicate stream is not.
            Assert.Contains("already acquiring", exception.Message);
            Assert.IsTrue(original.IsStreaming);
            Assert.IsTrue(device.IsAcquiring);
            Assert.IsFalse(duplicate.IsStreaming);
            Assert.AreEqual(0, stopped);

            // Stop the original stream and verify that the acquisition-stopped event is raised once.
            original.Stop();
            Assert.IsFalse(device.IsAcquiring);
            Assert.AreEqual(1, stopped);
        }
        finally
        {
            duplicate.Close();
            device.Close();
        }
    }

    /// <summary>
    /// Verifies that a subscriber exception rolls back stream and device acquisition state and permits a successful
    /// restart.
    /// </summary>
    /// <remarks>The stream and device remain non-streaming and non-acquiring after the failure. Removing the
    /// failing handler allows the stream to start and stop successfully.</remarks>
    [TestMethod]
    public void StartSubscriberThrows_StreamRollsBackAcquisitionAndCanRestart()
    {
        // Arrange a virtual device and stream, and subscribe to the acquisition-started event to throw an exception.
        var device = new VirtualCam();
        var stream = device.OpenDataStream();
        var failure = new InvalidOperationException("Started subscriber failed");
        EventHandler handler = (_, _) => throw failure;
        device.AcquisitionStarted += handler;
        try
        {
            // Assert that starting the stream throws the subscriber exception and rolls back stream and device acquisition state.
            Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => stream.Start()));
            Assert.IsFalse(stream.IsStreaming);
            Assert.IsFalse(device.IsAcquiring);
            device.AcquisitionStarted -= handler;
            stream.Start();
            Assert.IsTrue(stream.IsStreaming);
            stream.Stop();
        }
        finally
        {
            device.AcquisitionStarted -= handler;
            device.Close();
        }
    }

    /// <summary>
    /// Verifies that two virtual devices close concurrently and repeatedly complete without deadlocking when
    /// acquisition-stopping handlers stop each other's streams.
    /// </summary>
    /// <remarks>Runs the concurrent-close scenario across repeated iterations to reproduce cross-handler
    /// deadlock conditions.</remarks>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [TestMethod]
    public async Task ConcurrentClose_TwoVirtualDevicesWithCrossStoppingHandlers_CompletesRepeatedly()
    {
        // The test runs multiple iterations to increase the likelihood of reproducing the deadlock.
        for (int iteration = 0; iteration < 200; iteration++)
        {
            // Arrange two virtual devices and streams, and subscribe to the acquisition-stopping event to stop each other's streams.
            var firstDevice = new VirtualCam("First");
            var secondDevice = new VirtualCam("Second");
            var firstStream = firstDevice.OpenDataStream();
            var secondStream = secondDevice.OpenDataStream();
            using var barrier = new Barrier(2); // Synchronizes the two acquisition-stopping handlers to ensure they both reach the stopping point before either proceeds to stop the other stream.
            int started = 0;
            int stopped = 0;
            firstDevice.AcquisitionStarted += (_, _) => Interlocked.Increment(ref started);
            secondDevice.AcquisitionStarted += (_, _) => Interlocked.Increment(ref started);
            firstStream.Start();
            secondStream.Start();
            firstDevice.AcquisitionStopped += (_, _) => StopOther(firstDevice, secondStream);
            secondDevice.AcquisitionStopped += (_, _) => StopOther(secondDevice, firstStream);

            /// <summary>
            /// Stops the other stream after signaling the barrier and verifying that the acquisition lock is not held by the current thread.
            /// </summary>
            /// <param name="device">The device whose acquisition stopped event triggered this method.</param>
            /// <param name="otherStream">The other stream to stop.</param>
            void StopOther(GcDevice device, GcDataStream otherStream)
            {
                Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(GetAcquisitionLock(device).IsHeldByCurrentThread);
                Interlocked.Increment(ref stopped);
                otherStream.Stop();
            }

            // Assert that both streams are streaming and both devices are acquiring before closing them concurrently.
            Task Close(GcDevice device) => Task.Factory.StartNew(() =>
            {
                Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
                device.Close();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Assert that closing both devices concurrently completes without deadlocking, and that both acquisition-stopped events are raised and both streams are no longer streaming.
            await Task.WhenAll(Close(firstDevice), Close(secondDevice)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(2, started, $"Iteration {iteration}");
            Assert.AreEqual(2, stopped, $"Iteration {iteration}");
            Assert.IsFalse(firstDevice.IsAcquiring);
            Assert.IsFalse(secondDevice.IsAcquiring);
            Assert.IsFalse(firstStream.IsOpen);
            Assert.IsFalse(secondStream.IsOpen);
        }
    }

    /// <summary>
    /// Creates a mock camera with call-base behavior enabled.
    /// </summary>
    /// <returns>A mock camera configured to support one concurrent stream.</returns>
    private static Mock<MockableCam> CreateDevice()
    {
        var device = new Mock<MockableCam> { CallBase = true };
        device.SetupGet(d => d.MaxConcurrentStreams).Returns(1);
        return device;
    }

    /// <summary>
    /// Gets the acquisition lock associated with the specified device.
    /// </summary>
    /// <remarks>The lock is retrieved from the device's non-public <c>_acquisitionLock</c> field.</remarks>
    /// <param name="device">The device whose acquisition lock is retrieved.</param>
    /// <returns>The acquisition lock used by the specified device.</returns>
    private static Lock GetAcquisitionLock(GcDevice device) => (Lock)typeof(GcDevice).GetField("_acquisitionLock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(device);

    /// <summary>
    /// Invokes a non-public instance method on a device.
    /// </summary>
    /// <param name="device">The device on which to invoke the method.</param>
    /// <param name="method">The name of the non-public instance method to invoke.</param>
    /// <param name="args">The arguments to pass to the invoked method.</param>
    private static void Raise(GcDevice device, string method, params object[] args) => typeof(GcDevice).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(device, args);
}
