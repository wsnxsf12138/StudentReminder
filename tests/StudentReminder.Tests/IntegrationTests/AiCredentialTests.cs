using Microsoft.Data.Sqlite;
using StudentReminder.App;
using StudentReminder.Core;
using StudentReminder.Data;

namespace StudentReminder.Tests.IntegrationTests;

public sealed class AiCredentialTests
{
    [Fact]
    public async Task KeepsLegacyKeyAndPersistsMaskedAlternativesAndActiveProvider()
    {
        const string legacy = "synthetic-original-key";
        const string first = "demo-credential-first-1234";
        const string second = "demo-credential-second-5678";
        const string other = "demo-doubao-credential-9876";
        var directory = Directory.CreateTempSubdirectory("student-reminder-credential-");
        try
        {
            var dbPath = Path.Combine(directory.FullName, "settings.db");
            var repository = new SqliteMessageRepository(dbPath);
            await repository.InitializeAsync();
            var tokens = new DpapiSourceTokenStore(directory.FullName);
            await tokens.WriteAsync(SourceKeys.Hash("moect-ai", "deepseek"), legacy);

            await using var db = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await db.OpenAsync();
            using var settings = db.CreateCommand();
            settings.CommandText = """
                INSERT INTO app_settings(key,value_json)
                VALUES('ai-deepseek','{"Provider":"deepseek","Model":"synthetic-model"}');
                """;
            await settings.ExecuteNonQueryAsync();
            var oldProfile = Assert.IsType<AiProfile>(await repository.ReadAiProfileAsync("deepseek"));
            Assert.Null(oldProfile.CredentialId);
            Assert.Null(await repository.ReadActiveAiProviderAsync());
            var vault = new AiCredentialVault(tokens);
            Assert.Equal(legacy, await vault.ReadAsync(oldProfile.Provider, oldProfile.CredentialId, CancellationToken.None));

            Assert.Null(await vault.AddAsync("deepseek", legacy, CancellationToken.None));
            var firstId = Assert.IsType<Guid>(await vault.AddAsync("deepseek", first, CancellationToken.None));
            var secondId = Assert.IsType<Guid>(await vault.AddAsync("deepseek", second, CancellationToken.None));
            var otherId = Assert.IsType<Guid>(await vault.AddAsync("doubao", other, CancellationToken.None));
            Assert.NotEqual(firstId, secondId);
            Assert.Equal(firstId, await vault.AddAsync("deepseek", first, CancellationToken.None));
            await repository.SaveAiProfileAsync(oldProfile with { CredentialId = secondId });
            await repository.SaveAiProfileAsync(new("doubao", "synthetic-doubao") { CredentialId = otherId });

            var reopened = new SqliteMessageRepository(dbPath);
            var selection = Assert.IsType<AiProfile>(await reopened.ReadAiProfileAsync("deepseek"));
            Assert.Equal(secondId, selection.CredentialId);
            Assert.Equal("doubao", await reopened.ReadActiveAiProviderAsync());
            var reopenedVault = new AiCredentialVault(new DpapiSourceTokenStore(directory.FullName));
            var choices = await reopenedVault.ListAsync("deepseek", CancellationToken.None);
            Assert.Collection(choices,
                choice => Assert.Equal("原有密钥 · synt••••-key", choice.Label),
                choice => Assert.Equal("密钥 1 · demo••••1234", choice.Label),
                choice => Assert.Equal("密钥 2 · demo••••5678", choice.Label));
            Assert.Equal(second, await reopenedVault.ReadAsync(selection.Provider, selection.CredentialId, CancellationToken.None));
            Assert.Equal(first, await reopenedVault.ReadAsync(selection.Provider, firstId, CancellationToken.None));
            Assert.Equal(legacy, await reopenedVault.ReadAsync(selection.Provider, null, CancellationToken.None));
            Assert.Null(await reopenedVault.ReadAsync(selection.Provider, otherId, CancellationToken.None));

            settings.CommandText = "SELECT group_concat(value_json) FROM app_settings";
            var json = Assert.IsType<string>(await settings.ExecuteScalarAsync());
            foreach (var key in new[] { legacy, first, second, other })
                Assert.DoesNotContain(key, json);
        }
        finally { directory.Delete(recursive: true); }
    }
}
