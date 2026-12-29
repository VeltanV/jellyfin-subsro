using Jellyfin.Plugin.SubsRo.Exceptions;
using Jellyfin.Plugin.SubsRo.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubsRo.Tests;

public class ApiKeysTests
{
    private readonly ApiKeys _keys = new(NullLogger.Instance);
    private readonly List<string> _used = [];

    private Task<string> Run(string configured, Func<string, Exception?> fail, bool honor = true) =>
        _keys.TryEachAsync(
            configured,
            key =>
            {
                _used.Add(key);
                return fail(key) is { } ex ? Task.FromException<string>(ex) : Task.FromResult(key);
            },
            honor
        );

    private static QuotaExceededException Quota(int minutes) =>
        new(TimeSpan.FromMinutes(minutes), "quota");

    [Fact]
    public void Split_AcceptsSeparatorsAndDropsDuplicates()
    {
        Assert.Equal(["a", "b", "c"], ApiKeys.Split(" a, b;\nc ,a,"));
        Assert.Empty(ApiKeys.Split(null));
    }

    [Fact]
    public async Task ExhaustedKey_IsSkippedUntilItsWaitIsOver()
    {
        Assert.Equal("b", await Run("a,b", k => k == "a" ? Quota(10) : null));
        Assert.Equal("b", await Run("a,b", _ => null));
        Assert.Equal(["a", "b", "b"], _used);
    }

    [Fact]
    public async Task AllExhausted_ReportsTheShortestWait()
    {
        var first = await Assert.ThrowsAsync<QuotaExceededException>(() =>
            Run("a,b", k => Quota(k == "a" ? 60 : 5))
        );
        Assert.Equal(TimeSpan.FromMinutes(5), first.RetryAfter);

        _used.Clear();
        await Assert.ThrowsAsync<QuotaExceededException>(() => Run("a,b", _ => null));
        Assert.Empty(_used);
    }

    [Fact]
    public async Task QuotaCheck_IgnoresTheBlock()
    {
        await Assert.ThrowsAsync<QuotaExceededException>(() => Run("a", _ => Quota(10)));
        Assert.Equal("a", await Run("a", _ => null, honor: false));
    }

    [Fact]
    public async Task RefusedKey_FallsBackToTheNext()
    {
        Assert.Equal("b", await Run("a,b", k => k == "a" ? new InvalidApiKeyException() : null));
        await Assert.ThrowsAsync<InvalidApiKeyException>(() =>
            Run("a,b", _ => new InvalidApiKeyException())
        );
    }

    [Fact]
    public async Task RefusedAndExhausted_IsAQuotaError()
    {
        await Assert.ThrowsAsync<QuotaExceededException>(() =>
            Run("a,b", k => k == "a" ? Quota(10) : new InvalidApiKeyException())
        );
    }

    [Fact]
    public async Task UnavailableService_DoesNotTryOtherKeys()
    {
        await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            Run("a,b", _ => new ServiceUnavailableException(null))
        );
        Assert.Equal(["a"], _used);
    }
}
