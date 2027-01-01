using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;

namespace RESPite.Benchmark;

/// <summary>
/// <c>--alloc-types</c>: the runtime's sampled allocation events (GCAllocationTick, one per ~100 KB allocated), tallied by
/// type over the timed phase. The amounts are estimates, good for ranking, not for exact bytes.
/// </summary>
internal sealed class AllocationSampler : EventListener
{
    private const int AllocationTick = 10;
    private const EventKeywords GcKeyword = (EventKeywords)0x1;

    private readonly Dictionary<string, long> _bytes = [];
    private volatile bool _recording;

    public void Start()
    {
        lock (_bytes) _bytes.Clear();
        _recording = true;
    }

    public List<KeyValuePair<string, long>> Stop()
    {
        _recording = false;
        lock (_bytes) return _bytes.OrderByDescending(p => p.Value).ToList();
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(eventSource, EventLevel.Verbose, GcKeyword);
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        var e = eventData;
        if (!_recording || e.EventId != AllocationTick || e.Payload is null || e.PayloadNames is null) return;
        string? type = null;
        long amount = 0;
        for (int i = 0; i < e.PayloadNames.Count; i++)
        {
            switch (e.PayloadNames[i])
            {
                case "TypeName": type = e.Payload[i] as string; break;
                case "AllocationAmount64": amount = Convert.ToInt64(e.Payload[i]); break;
                case "AllocationAmount" when amount == 0: amount = Convert.ToInt64(e.Payload[i]); break;
            }
        }

        if (type is null) return;
        lock (_bytes)
        {
            _bytes.TryGetValue(type, out var total);
            _bytes[type] = total + amount;
        }
    }
}
