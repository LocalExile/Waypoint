using Waypoint;

namespace Waypoint.Tests;

public class SearchDebounceTests
{
    static void WaitUntil(Func<bool> done)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < end) Thread.Sleep(10);
    }

    [Fact]
    public void Keys_typed_close_together_refresh_once_after_the_pause()
    {
        int runs = 0;
        using var debounce = new SearchDebounce(a => a(), 120);
        void Refresh() => Interlocked.Increment(ref runs);
        for (int i = 0; i < 6; i++) { debounce.Request(Refresh); Thread.Sleep(20); }
        Assert.Equal(0, Volatile.Read(ref runs));
        WaitUntil(() => Volatile.Read(ref runs) > 0);
        Thread.Sleep(250);
        Assert.Equal(1, Volatile.Read(ref runs));
    }

    [Fact]
    public void Different_refreshes_asked_together_all_run_once_in_order()
    {
        var order = new List<string>();
        using var debounce = new SearchDebounce(a => a(), 50);
        void A() { lock (order) order.Add("a"); }
        void B() { lock (order) order.Add("b"); }
        debounce.Request(A); debounce.Request(B); debounce.Request(A);
        WaitUntil(() => { lock (order) return order.Count >= 2; });
        Thread.Sleep(150);
        lock (order) Assert.Equal(["a", "b"], order);
    }

    [Fact]
    public void A_disposed_debounce_runs_nothing()
    {
        int runs = 0;
        var debounce = new SearchDebounce(a => a(), 50);
        debounce.Request(() => Interlocked.Increment(ref runs));
        debounce.Dispose();
        Thread.Sleep(250);
        Assert.Equal(0, Volatile.Read(ref runs));
        debounce.Request(() => Interlocked.Increment(ref runs));
        Thread.Sleep(150);
        Assert.Equal(0, Volatile.Read(ref runs));
    }
}
