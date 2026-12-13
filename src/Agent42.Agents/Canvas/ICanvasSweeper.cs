namespace Agent42.Agents;

/// <summary>
/// The port the canvas index grain uses to start an idle sweep (ADR 0166 amendment, plan 3 item B). The grain lives in Agents and
/// cannot reach the Backend's <c>CanvasService</c>, whose delete path (share link, grain, blobs, index row, byte counter) the sweep
/// must reuse exactly; Backend implements this over it. The grain resolves it OPTIONALLY: a host without it ticks harmlessly and
/// deletes nothing.
///
/// <para><b>Fire and forget by design.</b> The sweep calls back into the index grain (remove the row, move the byte counter). A tick
/// that awaited it would be waiting on its own grain's mailbox, so the implementation runs the sweep off the tick and the tick only
/// asks.</para>
/// </summary>
public interface ICanvasSweeper
{
    /// <summary>Starts one sweep of the user's canvases unless one is already running for that user. Returns at once.</summary>
    void StartSweep(string userId);
}
