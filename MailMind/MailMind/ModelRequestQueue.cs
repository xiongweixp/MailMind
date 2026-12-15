using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace MailMind;

internal static class ModelRequestQueue
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<IDisposable> EnterAsync(string address, CancellationToken token)
    {
        var uri = new Uri(address);
        string host = uri.IsLoopback ? "loopback" : uri.IdnHost;
        string key = $"{uri.Scheme}://{host}:{uri.Port}";
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        return new Lease(gate);
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? gate;
        public Lease(SemaphoreSlim gate) => this.gate = gate;
        public void Dispose() => Interlocked.Exchange(ref gate, null)?.Release();
    }
}
