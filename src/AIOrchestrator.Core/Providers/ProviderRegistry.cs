using System.Collections.Concurrent;

namespace AIOrchestrator.Core.Providers;

/// <summary>
/// Thread-safe in-memory inventory of provider adapters.
/// Registration is explicit; duplicate provider identifiers are rejected.
/// </summary>
public sealed class ProviderRegistry
{
    private readonly ConcurrentDictionary<string, IAiProvider> _providers =
        new(StringComparer.OrdinalIgnoreCase);

    public int Count => _providers.Count;

    public void Register(IAiProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        if (string.IsNullOrWhiteSpace(provider.ProviderId))
            throw new ArgumentException("ProviderId must not be empty.", nameof(provider));

        if (!_providers.TryAdd(provider.ProviderId.Trim(), provider))
            throw new InvalidOperationException(
                $"A provider with ID '{provider.ProviderId}' is already registered.");
    }

    public bool TryGet(string providerId, out IAiProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            provider = null;
            return false;
        }

        return _providers.TryGetValue(providerId.Trim(), out provider);
    }

    public IReadOnlyList<IAiProvider> GetAll() =>
        _providers.Values
            .OrderBy(provider => provider.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public bool Remove(string providerId) =>
        !string.IsNullOrWhiteSpace(providerId) && _providers.TryRemove(providerId.Trim(), out _);
}
