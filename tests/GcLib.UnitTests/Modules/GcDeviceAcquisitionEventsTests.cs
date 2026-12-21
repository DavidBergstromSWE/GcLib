using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GcLib.UnitTests.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace GcLib.UnitTests.Modules;

[TestClass]
[DoNotParallelize]
public class GcDeviceAcquisitionEventsTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CoordinatedAcquisition_EventsRunInOrderAfterLockIsReleased(bool stopping)
    {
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

        void Record(string notification)
        {
            Assert.IsFalse(GetAcquisitionLock(device.Object).IsHeldByCurrentThread);
            Assert.AreEqual(callingThread, Environment.CurrentManagedThreadId);
            notifications.Add(notification);
        }

        void RaiseEvents()
        {
            Raise(device.Object, "OnAcquisitionStarted");
            Raise(device.Object, "OnAcquisitionAborted", abortedArgs);
            Raise(device.Object, "OnAcquisitionStopped");
            Assert.IsEmpty(notifications);
        }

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

        Assert.AreSequenceEqual(new[] { "Started", "Aborted", "Stopped" }, notifications);
        coordinator.StopStream("Stream");
        Assert.HasCount(3, notifications);
    }

    [TestMethod]
    public void StartFailure_DiscardsQueuedEventsAndReleasesStreamSlot()
    {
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

        Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => coordinator.StartStream("First")));
        Assert.AreEqual(0, notifications);

        device.Setup(d => d.StartAcquisition()).Callback(() => Raise(device.Object, "OnAcquisitionStarted"));
        coordinator.StartStream("Second");
        coordinator.StopStream("Second");
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    public void SubscriberThrows_RemainingEventsAreRaisedAndQueueIsDetached()
    {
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

        Assert.AreSame(failure, Assert.Throws<InvalidOperationException>(() => coordinator.StartStream("Stream")));
        Assert.AreSequenceEqual(new[] { "Started", "Aborted", "Stopped" }, notifications);
        coordinator.StopStream("Stream");
        Assert.HasCount(3, notifications);
    }

    [TestMethod]
    public void StopFailure_FlushesEventsAndPreservesOperationAndSubscriberExceptions()
    {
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

        var exception = Assert.Throws<AggregateException>(() => coordinator.StopStream("Stream"));

        Assert.AreSequenceEqual(new Exception[] { operationFailure, subscriberFailure }, exception.InnerExceptions);
        Assert.AreEqual(1, notifications);
        Assert.AreEqual(1, abortedNotifications);
        coordinator.StopStream("Stream");
        Assert.AreEqual(1, notifications);
        coordinator.StartStream("AnotherStream");
        device.Setup(d => d.StopAcquisition()).Callback(() => { });
        coordinator.StopStream("AnotherStream");
    }

    [TestMethod]
    public void WorkerThreadEvent_IsRaisedImmediatelyWhileCoordinatorOwnsLock()
    {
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

        coordinator.StartStream("Stream");
        coordinator.StopStream("Stream");
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    public void NestedDeviceOperation_DoesNotFlushOuterDevicesEvents()
    {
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

        outerCoordinator.StartStream("Outer");
        Assert.AreEqual(1, outerNotifications);
        outerCoordinator.StopStream("Outer");
        innerCoordinator.StopStream("Inner");
    }

    [TestMethod]
    public void ReentrantCoordinatorEarlyReturns_LeaveEventsForOutermostOperation()
    {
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

        coordinator.StartStream("Outer");
        coordinator.StopStream("Outer");
        Assert.AreEqual(1, notifications);
        device.Verify(d => d.StartAcquisition(), Times.Once);
        device.Verify(d => d.StopAcquisition(), Times.Once);
    }

    [TestMethod]
    public void DuplicateStreamStart_DoesNotStopExistingAcquisition()
    {
        var device = new VirtualCam();
        var original = device.OpenDataStream("SharedStream");
        var duplicate = new GcDataStream(device, original.StreamID);
        int stopped = 0;
        device.AcquisitionStopped += (_, _) => stopped++;
        try
        {
            original.Start();

            var exception = Assert.Throws<InvalidOperationException>(() => duplicate.Start());

            StringAssert.Contains(exception.Message, "already acquiring");
            Assert.IsTrue(original.IsStreaming);
            Assert.IsTrue(device.IsAcquiring);
            Assert.IsFalse(duplicate.IsStreaming);
            Assert.AreEqual(0, stopped);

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

    [TestMethod]
    public void StartSubscriberThrows_StreamRollsBackAcquisitionAndCanRestart()
    {
        var device = new VirtualCam();
        var stream = device.OpenDataStream();
        var failure = new InvalidOperationException("Started subscriber failed");
        EventHandler handler = (_, _) => throw failure;
        device.AcquisitionStarted += handler;
        try
        {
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

    [TestMethod]
    public async Task ConcurrentClose_TwoVirtualDevicesWithCrossStoppingHandlers_CompletesRepeatedly()
    {
        for (int iteration = 0; iteration < 200; iteration++)
        {
            var firstDevice = new VirtualCam("First");
            var secondDevice = new VirtualCam("Second");
            var firstStream = firstDevice.OpenDataStream();
            var secondStream = secondDevice.OpenDataStream();
            using var barrier = new Barrier(2);
            int started = 0;
            int stopped = 0;
            firstDevice.AcquisitionStarted += (_, _) => Interlocked.Increment(ref started);
            secondDevice.AcquisitionStarted += (_, _) => Interlocked.Increment(ref started);
            firstStream.Start();
            secondStream.Start();
            firstDevice.AcquisitionStopped += (_, _) => StopOther(firstDevice, secondStream);
            secondDevice.AcquisitionStopped += (_, _) => StopOther(secondDevice, firstStream);

            void StopOther(GcDevice device, GcDataStream otherStream)
            {
                Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(GetAcquisitionLock(device).IsHeldByCurrentThread);
                Interlocked.Increment(ref stopped);
                otherStream.Stop();
            }

            Task Close(GcDevice device) => Task.Factory.StartNew(() =>
            {
                Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
                device.Close();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await Task.WhenAll(Close(firstDevice), Close(secondDevice)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(2, started, $"Iteration {iteration}");
            Assert.AreEqual(2, stopped, $"Iteration {iteration}");
            Assert.IsFalse(firstDevice.IsAcquiring);
            Assert.IsFalse(secondDevice.IsAcquiring);
            Assert.IsFalse(firstStream.IsOpen);
            Assert.IsFalse(secondStream.IsOpen);
        }
    }

    private static Mock<MockableCam> CreateDevice()
    {
        var device = new Mock<MockableCam> { CallBase = true };
        device.SetupGet(d => d.MaxConcurrentStreams).Returns(1);
        return device;
    }

    private static Lock GetAcquisitionLock(GcDevice device) =>
        (Lock)typeof(GcDevice).GetField("_acquisitionLock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(device);

    private static void Raise(GcDevice device, string method, params object[] args) =>
        typeof(GcDevice).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(device, args);
}
