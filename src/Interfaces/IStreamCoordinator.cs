namespace GcLib;

/// <summary>
/// Coordinates acquisition and release of datastreams.
/// </summary>
internal interface IStreamCoordinator
{
    /// <summary>
    /// Starts acquisition of specified datastream.
    /// </summary>
    /// <param name="dataStreamID">Identifier of datastream.</param>
    void StartStream(string dataStreamID) => StartStream(dataStreamID, out _);

    /// <summary>
    /// Starts acquisition and reports success before invoking acquisition event handlers.
    /// </summary>
    /// <param name="dataStreamID">Identifier of datastream.</param>
    /// <param name="acquisitionStarted">True if this invocation successfully started or joined acquisition, even if an event handler subsequently throws.</param>
    void StartStream(string dataStreamID, out bool acquisitionStarted);

    /// <summary>
    /// Stops acquisition of specified datastream.
    /// </summary>
    /// <param name="dataStreamID">Identifier of datastream.</param>
    void StopStream(string dataStreamID);
}
