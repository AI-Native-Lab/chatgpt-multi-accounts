namespace ChatGPTMultiAccounts.Core;

// One schedule per local profile. Only the UI thread changes it. A new login or
// window supersedes any request still running for the previous session.
internal sealed class UsageRefresh
{
    SignIn? login;
    int? pid;
    long authWrite;
    long due, revision, nextFocus;
    long? running;
    int failures;
    public bool Urgent { get; private set; }
    public bool Checking => running != null;
    public bool Failed => failures > 0;
    public bool Due(long now) => login != null && !Checking && now >= due;

    public void Observe(SignIn? current, int? window, long stamp, long now)
    {
        if (current?.Mode != "chatgpt") current = null;
        bool changed = login != current || stamp != authWrite || (window != null && pid != window);
        bool first = revision == 0;
        login = current;
        pid = window;
        authWrite = stamp;
        if (!changed) return;
        revision++;
        failures = 0;
        due = now;
        nextFocus = now + 15000;
        Urgent = current != null && (!first || window != null);
    }

    public void Activated(long now)
    {
        if (login == null || Checking || now < nextFocus) return;
        due = now;
        Urgent = true;
    }

    public long Begin(long now)
    {
        if (!Due(now)) throw new InvalidOperationException("No limit refresh pending.");
        running = ++revision;
        nextFocus = now + 15000;
        Urgent = false;
        return revision;
    }

    public bool Current(long request) => request == revision && running == request;

    public bool Finish(long request, long now, bool success)
    {
        if (running != request) return false;
        running = null;
        if (revision != request) return false;
        failures = success ? 0 : failures + 1;
        due = now + (failures switch { 0 => 300000, 1 => 4000, 2 => 15000, _ => 90000 });
        return true;
    }
}
