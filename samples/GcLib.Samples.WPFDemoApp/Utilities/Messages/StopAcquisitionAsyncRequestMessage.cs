using CommunityToolkit.Mvvm.Messaging.Messages;
using System.Threading.Tasks;

namespace WPFDemoApp.Utilities.Messages;

/// <summary>
/// A message requesting all active acquisitions to stop, returning the task.
/// </summary>
internal sealed class StopAcquisitionAsyncRequestMessage : AsyncRequestMessage<Task> { }