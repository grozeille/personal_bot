using System.Collections.Concurrent;

namespace LocalVoiceServer.Charm;

/// <summary>
/// Garde-fous et approbations tactiles ✗ / ✓ pour les actions sensibles :
/// diffuse approval_request sur /charm/events et applique un fail-safe strict
/// (sans réponse explicite approved=true avant l'expiration, l'action est ANNULÉE).
/// </summary>
public sealed class ApprovalManager
{
    private sealed record PendingEntry(
        string Id,
        string Title,
        string Summary,
        string? ActionPayload,
        int TimeoutSeconds,
        DateTime CreatedAtUtc,
        TaskCompletionSource<ApprovalOutcome> Tcs);

    private readonly CharmServerOptions _options;
    private readonly CharmEventsHub _eventsHub;
    private readonly ICharmAvatarBridge _avatarBridge;
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new(StringComparer.OrdinalIgnoreCase);

    public ApprovalManager(
        CharmServerOptions options,
        CharmEventsHub eventsHub,
        ICharmAvatarBridge avatarBridge)
    {
        _options = options;
        _eventsHub = eventsHub;
        _avatarBridge = avatarBridge;
        _eventsHub.ApprovalResponded += OnApprovalResponded;
    }

    public bool RequiresApproval(string? actionType)
    {
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return false;
        }
        return _options.RequireApprovalFor.Any(r =>
            string.Equals(r, actionType.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<object> GetPendingApprovals() =>
        _pending.Values.Select(p => (object)new
        {
            id = p.Id,
            title = p.Title,
            summary = p.Summary,
            timeout_sec = p.TimeoutSeconds,
            created_at_utc = p.CreatedAtUtc.ToString("O"),
        }).ToList();

    public bool TryResolve(string id, bool approved)
    {
        if (string.IsNullOrWhiteSpace(id) || !_pending.TryRemove(id.Trim(), out PendingEntry? entry))
        {
            return false;
        }
        entry.Tcs.TrySetResult(approved ? ApprovalOutcome.Approved : ApprovalOutcome.Rejected);
        return true;
    }

    public async Task<ApprovalResult> RequestApprovalAsync(
        string title,
        string summary,
        string? actionPayload = null,
        TimeSpan? timeoutOverride = null,
        CancellationToken ct = default)
    {
        TimeSpan timeout = timeoutOverride is { } t && t > TimeSpan.Zero
            ? t
            : TimeSpan.FromSeconds(Math.Clamp(_options.ApprovalTimeoutSeconds, 1, 300));
        int timeoutSec = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));

        string id = $"apr_{Guid.NewGuid():N}"[..12];
        var tcs = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new PendingEntry(id, title, summary, actionPayload, timeoutSec, DateTime.UtcNow, tcs);
        _pending[id] = entry;

        await _avatarBridge.SendEmotionAsync("confirm", timeoutSec * 1000, ct).ConfigureAwait(false);
        await _eventsHub.BroadcastApprovalRequestAsync(id, title, summary, timeoutSec, ct).ConfigureAwait(false);

        ApprovalOutcome outcome;
        try
        {
            outcome = await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _pending.TryRemove(id, out _);
            outcome = ApprovalOutcome.Expired;
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            outcome = ApprovalOutcome.Expired;
        }

        await _avatarBridge.SendEmotionAsync(outcome == ApprovalOutcome.Approved ? "happy" : "neutral", 2000, CancellationToken.None)
            .ConfigureAwait(false);

        return new ApprovalResult(id, outcome, title, summary, actionPayload);
    }

    private void OnApprovalResponded(string id, bool approved) => TryResolve(id, approved);
}
