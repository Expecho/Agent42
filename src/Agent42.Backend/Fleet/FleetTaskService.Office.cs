using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class FleetTaskService
{
    /// <summary>
    /// The virtual office's view of one task (ADR 0173): every event goes through a per-task mapper that reads ids, names and types only,
    /// and the signals go to the presence hub. Null (nothing registered) costs nothing.
    /// </summary>
    private Action<FleetEvent>? OfficeObserver(FleetTaskRecord record)
    {
        if (office is null)
        {
            return null;
        }

        var mapper = new OfficeFleetMapper(record.Id);
        return evt =>
        {
            foreach (var signal in mapper.Map(evt.Type, evt.Data))
            {
                office.Report(record.UserId, signal);
            }
        };
    }
}
