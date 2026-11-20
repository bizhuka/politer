using System.Diagnostics;

namespace Politer.Core.Text;

public static class KeyWait
{
    /// <summary>
    /// Waits until <paramref name="isHeld"/> is false. Returns false on timeout, in which case
    /// the caller must not inject keys: with Win held, Ctrl+C would become Win+Ctrl+C.
    /// <paramref name="onStillHeld"/> runs once if the keys are still down after <paramref name="hintAfter"/>.
    /// </summary>
    public static async Task<bool> UntilReleasedAsync(Func<bool> isHeld, TimeSpan timeout, TimeSpan hintAfter, Action? onStillHeld = null)
    {
        var sw = Stopwatch.StartNew();
        bool hinted = false;
        while (isHeld())
        {
            if (sw.Elapsed >= timeout) return false;
            if (!hinted && sw.Elapsed >= hintAfter)
            {
                hinted = true;
                onStillHeld?.Invoke();
            }
            await Task.Delay(15);
        }
        return true;
    }
}
