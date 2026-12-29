using System.Collections.Concurrent;
using Jellyfin.Plugin.SubsRo.Exceptions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubsRo.Utilities;

/// <summary>
/// Uses the configured API keys in order: the next one takes over when a key has no quota left
/// or is refused.
/// </summary>
internal sealed class ApiKeys
{
    private static readonly TimeSpan DefaultQuotaBackoff = TimeSpan.FromMinutes(30);
    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    private readonly ConcurrentDictionary<string, DateTime> _blockedUntil = new();
    private readonly ILogger _logger;

    public ApiKeys(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Splits the configured value into keys.
    /// </summary>
    public static string[] Split(string? value) =>
        (value ?? string.Empty)
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Distinct()
            .ToArray();

    /// <summary>
    /// Runs a request with the first key that accepts it.
    /// </summary>
    /// <param name="configured">The configured value, holding one or more keys.</param>
    /// <param name="request">The request to run with a single key.</param>
    /// <param name="honorQuotaBlock">Whether keys that ran out of quota are skipped.</param>
    /// <returns>The result of the request.</returns>
    /// <exception cref="QuotaExceededException">No key has quota left.</exception>
    /// <exception cref="InvalidApiKeyException">Every key was refused.</exception>
    public async Task<T> TryEachAsync<T>(
        string configured,
        Func<string, Task<T>> request,
        bool honorQuotaBlock = true
    )
    {
        var keys = Split(configured);
        TimeSpan? shortestWait = null;
        string? quotaMessage = null;
        InvalidApiKeyException? refused = null;

        for (var i = 0; i < keys.Length; i++)
        {
            if (
                honorQuotaBlock
                && _blockedUntil.TryGetValue(keys[i], out var until)
                && until > DateTime.UtcNow
            )
            {
                Wait(until - DateTime.UtcNow);
                continue;
            }

            try
            {
                return await request(keys[i]).ConfigureAwait(false);
            }
            catch (QuotaExceededException ex)
            {
                var wait = ex.RetryAfter ?? DefaultQuotaBackoff;
                _blockedUntil[keys[i]] = DateTime.UtcNow + wait;
                quotaMessage = ex.Message;
                Wait(wait);
                LogSkipped(i, keys.Length, ex.Message);
            }
            catch (InvalidApiKeyException ex)
            {
                refused = ex;
                LogSkipped(i, keys.Length, ex.Message);
            }
        }

        // A key that is only out of quota works again later, so that wins over refused keys
        if (shortestWait != null)
        {
            throw new QuotaExceededException(
                shortestWait,
                quotaMessage ?? "Subs.ro API quota exceeded, not retrying yet"
            );
        }

        throw refused ?? new InvalidApiKeyException("No Subs.ro API key is configured");

        void Wait(TimeSpan wait)
        {
            if (shortestWait == null || wait < shortestWait)
            {
                shortestWait = wait;
            }
        }
    }

    private void LogSkipped(int index, int count, string message)
    {
        // The position, never the key itself
        if (count > 1)
        {
            _logger.LogWarning(
                "Subs.ro: API key {Number} of {Count} can't be used: {Message}",
                index + 1,
                count,
                message
            );
        }
    }
}
