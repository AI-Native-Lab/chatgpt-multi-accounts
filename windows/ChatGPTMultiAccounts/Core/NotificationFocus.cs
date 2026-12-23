namespace ChatGPTMultiAccounts.Core;

internal enum DefaultActivation { Other, Existing, SystemToast }

// An Electron open callback and Windows package activation are independent.
// The second browser can take several seconds to show its window. Only correct
// a verified default browser, at most once per foreground transition.
internal sealed class NotificationFocus(int issuer, DateTimeOffset clicked, uint? input)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(8);
    int last;
    bool stopped;

    internal bool Candidate(int foreground, DateTimeOffset now)
    {
        if (stopped || now < clicked || now - clicked > Lifetime) return false;
        if (foreground == 0 || last == foreground) return false;
        last = foreground;
        return foreground != issuer;
    }

    internal bool Restore(DefaultActivation activation, DateTimeOffset now, uint? sample, uint? current)
    {
        if (stopped || now < clicked || now - clicked > Lifetime || sample == null || current != sample)
            return false;
        if (activation == DefaultActivation.SystemToast) return true;
        if (activation == DefaultActivation.Existing && input == current && now - clicked < TimeSpan.FromSeconds(3))
            return true;
        // The user switched windows. Do not follow them.
        stopped = true;
        return false;
    }
}
