using System.Diagnostics.Eventing.Reader;
using System.Xml.Linq;

namespace ChatGPTMultiAccounts.Core;

// Only invoked for a newly foregrounded default ChatGPT browser launched by the
// Windows notification service without button arguments. Closing, dismissing or
// timing out a toast alone is never a signal to activate a window.
internal static class WindowsToast
{
    internal readonly record struct Entry(int Event, int Service, string TrackingId, DateTimeOffset Time);
    const string Channel = "Microsoft-Windows-PushNotification-Platform/Operational";
    const string Filter = "*[System[(EventID=2418 or EventID=3054)] and " +
        "EventData[Data[@Name='AppUserModelId']='OpenAI.Codex_2p2nqsd0c76g0!App']]";

    internal static DateTimeOffset? FindDelivery(DateTimeOffset launch)
    {
        try
        {
            var query = new EventLogQuery(Channel, PathType.LogName, Filter) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var events = new List<Entry>();
            for (int i = 0; i < 256; i++)
            {
                using var record = reader.ReadEvent();
                if (record == null) break;
                if (record.TimeCreated is not DateTime at || record.ProcessId is not int service) continue;
                if (at < launch.AddHours(-1)) break;
                var xml = XElement.Parse(record.ToXml());
                var tracking = xml.Descendants().FirstOrDefault(n => n.Name.LocalName == "Data"
                    && (string?)n.Attribute("Name") == "TrackingId")?.Value;
                if (!string.IsNullOrEmpty(tracking)) events.Add(new(record.Id, service, tracking, at));
            }
            return Match(events, launch);
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or
            System.Security.SecurityException or System.Xml.XmlException) { return null; }
    }

    internal static DateTimeOffset? Match(List<Entry> events, DateTimeOffset launch)
    {
        // 3054 is cancellation, NOT a click. Its sole purpose is to connect an
        // independently verified activation to the original 2418 submission.
        var ends = events.Where(x => x.Event == 3054 && Math.Abs((x.Time - launch).TotalMilliseconds) <= 400).ToList();
        if (ends.Count != 1) return null;
        var end = ends[0];
        var submitted = events.Where(x => x.Event == 2418 && x.Service == end.Service && x.TrackingId == end.TrackingId
            && x.Time <= end.Time && x.Time >= launch.AddHours(-1)).ToList();
        if (submitted.Count != 1) return null;
        var sent = submitted[0].Time;
        // Reject a burst rather than inferring an account from order.
        return events.Count(x => x.Event == 2418 && Math.Abs((x.Time - sent).TotalMilliseconds) <= 250) == 1 ? sent : null;
    }
}
