using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace GrainLedger.Api.Features.Exports;

internal sealed class ExportReadinessCache(IHostEnvironment environment, TimeProvider clock, IConfiguration configuration)
{
    private readonly int _ttlSeconds = configuration.GetValue<int?>("Exports:ReadinessCacheSeconds")
        ?? (environment.IsEnvironment("Testing") ? 0 : 30);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _validUntil = new(StringComparer.Ordinal);

    public async Task<bool> CheckAsync(string key, Func<CancellationToken, Task<bool>> probe, CancellationToken ct)
    {
        if (_ttlSeconds <= 0)
            return await probe(ct);

        if (_validUntil.TryGetValue(key, out var expiry) && clock.GetUtcNow() < expiry)
            return true;

        var ready = await probe(ct);
        if (ready)
            _validUntil[key] = clock.GetUtcNow().AddSeconds(_ttlSeconds);
        else
            _validUntil.TryRemove(key, out _);
        return ready;
    }
}
