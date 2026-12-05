using System.Text.Json;
using StudentReminder.Core;

namespace StudentReminder.App;

internal sealed record AiCredentialChoice(Guid? Id, string Label, bool IsNew = false);

internal sealed class AiCredentialVault(ISourceTokenStore tokens)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<IReadOnlyList<AiCredentialChoice>> ListAsync(string provider, CancellationToken ct)
    {
        var stored = await ReadCatalogAsync(provider, ct);
        var legacy = await ReadAsync(provider, null, ct);
        var choices = new List<AiCredentialChoice>();
        if (legacy is not null) choices.Add(new(null, $"原有密钥 · {Mask(legacy)}"));
        choices.AddRange(stored.Select((entry, index) => new AiCredentialChoice(entry.Id, $"密钥 {index + 1} · {Mask(entry.Value)}")));
        return choices;
    }

    public async Task<string?> ReadAsync(string provider, Guid? id, CancellationToken ct)
    {
        if (id is null) return await tokens.ReadAsync(SourceKeys.Hash("moect-ai", provider), ct);
        return (await ReadCatalogAsync(provider, ct)).FirstOrDefault(entry => entry.Id == id)?.Value;
    }

    public async Task<Guid?> AddAsync(string provider, string key, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (key == await ReadAsync(provider, null, ct)) return null;
            var stored = await ReadCatalogAsync(provider, ct);
            var existing = stored.FirstOrDefault(entry => entry.Value == key);
            if (existing is not null) return existing.Id;
            var entry = new Entry(Guid.NewGuid(), key);
            stored.Add(entry);
            await tokens.WriteAsync(CatalogId(provider), JsonSerializer.Serialize(stored), ct);
            return entry.Id;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(string provider, Guid? id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (id is null)
            {
                await tokens.DeleteAsync(SourceKeys.Hash("moect-ai", provider), ct);
                return;
            }
            var stored = await ReadCatalogAsync(provider, ct);
            if (stored.RemoveAll(entry => entry.Id == id) == 0) return;
            if (stored.Count == 0)
                await tokens.DeleteAsync(CatalogId(provider), ct);
            else
                await tokens.WriteAsync(CatalogId(provider), JsonSerializer.Serialize(stored), ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<Entry>> ReadCatalogAsync(string provider, CancellationToken ct)
    {
        var json = await tokens.ReadAsync(CatalogId(provider), ct);
        return json is null ? [] : JsonSerializer.Deserialize<List<Entry>>(json) ?? throw new JsonException();
    }

    private static string CatalogId(string provider) => SourceKeys.Hash("ai-key-catalog", provider);

    private static string Mask(string key) => key.Length switch
    {
        >= 12 => $"{key[..4]}••••{key[^4..]}",
        >= 5 => $"{key[0]}••••{key[^2..]}",
        _ => "••••"
    };

    private sealed record Entry(Guid Id, string Value);
}
