using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace MyTelegram.Messenger.Services.Phone;

/// <summary>The group-call media server (SFU) that carries a call's audio.</summary>
public interface IGroupCallMediaServer
{
    bool IsConfigured { get; }

    /// <summary>
    /// Allocates a connection from the client's join <paramref name="paramsJson"/>. <paramref name="key"/> names
    /// it within the call: the user id for the call itself, <c>{userId}:presentation</c> for a screen share.
    /// </summary>
    Task<GroupCallMediaJoinResult> JoinAsync(long callId, string key, string paramsJson, CancellationToken cancellationToken = default);

    Task LeaveAsync(long callId, string key, CancellationToken cancellationToken = default);

    Task EndAsync(long callId, CancellationToken cancellationToken = default);

    /// <summary>The SSRCs the SFU is forwarding in the call, or null when it cannot be asked.</summary>
    Task<IReadOnlySet<int>?> GetSourcesAsync(long callId, CancellationToken cancellationToken = default);

    /// <summary>Starts server-side audio recording on the SFU for <paramref name="callId"/>.</summary>
    Task<GroupCallRecordingStartResult?> StartRecordingAsync(
        long callId,
        string? title = null,
        bool video = false,
        bool portrait = false,
        CancellationToken cancellationToken = default)
        => Task.FromResult<GroupCallRecordingStartResult?>(null);

    /// <summary>Stops an active recording on the SFU and returns its metadata and download path.</summary>
    Task<GroupCallRecordingStopResult?> StopRecordingAsync(
        long callId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<GroupCallRecordingStopResult?>(null);

    /// <summary>Downloads the finalized recording bytes from the SFU.</summary>
    Task<byte[]?> DownloadRecordingAsync(
        long callId,
        string recordingId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<byte[]?>(null);

    /// <summary>Deletes a downloaded recording artifact from the SFU to free memory/disk.</summary>
    Task DeleteRecordingAsync(
        long callId,
        string recordingId,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

public sealed record GroupCallRecordingStartResult(string RecordingId, long StartedAt, string? Title);

public sealed record GroupCallRecordingStopResult(
    string RecordingId,
    string MimeType,
    int DurationSeconds,
    long Size,
    long Packets,
    string? Title,
    string? DownloadPath);

/// <summary>
/// The SFU's answer to a join: the Jingle <c>transport</c> to connect to, the <c>video</c> section of the
/// connection params, and the video endpoint id other clients key this participant's video on.
/// </summary>
public sealed record GroupCallMediaJoinResult(JsonObject Transport, JsonObject? Video, string? Endpoint);

/// <summary>The client's join parameters cannot form a connection (the SFU answered 400).</summary>
public sealed class GroupCallJoinParamsInvalidException(string message) : Exception(message);

public sealed class GroupCallMediaServer(
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<GroupCallMediaServer> logger)
    : IGroupCallMediaServer, ISingletonDependency
{
    private static readonly HttpClient Http = new();

    private string? BaseUrl => options.CurrentValue.GroupCallSfu?.Url?.TrimEnd('/');

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl);

    public async Task<GroupCallMediaJoinResult> JoinAsync(long callId, string key, string paramsJson, CancellationToken cancellationToken = default)
    {
        using var timeout = Deadline(cancellationToken);
        using var response = await Http.PostAsJsonAsync(
            $"{BaseUrl}/v1/calls/{callId}/participants/{Uri.EscapeDataString(key)}",
            new { @params = paramsJson },
            timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        if ((int)response.StatusCode == 400)
        {
            throw new GroupCallJoinParamsInvalidException(body);
        }

        response.EnsureSuccessStatusCode();
        var answer = JsonNode.Parse(body) as JsonObject;
        if (answer?["transport"] is not JsonObject transport)
        {
            throw new InvalidOperationException($"SFU join answer has no transport: {body}");
        }

        return new GroupCallMediaJoinResult(
            (JsonObject)transport.DeepClone(),
            answer["video"]?.DeepClone() as JsonObject,
            answer["endpoint"]?.GetValue<string>());
    }

    public async Task LeaveAsync(long callId, string key, CancellationToken cancellationToken = default)
    {
        await SendDeleteAsync($"{BaseUrl}/v1/calls/{callId}/participants/{Uri.EscapeDataString(key)}", cancellationToken);
    }

    public async Task EndAsync(long callId, CancellationToken cancellationToken = default)
    {
        await SendDeleteAsync($"{BaseUrl}/v1/calls/{callId}", cancellationToken);
    }

    public async Task<IReadOnlySet<int>?> GetSourcesAsync(long callId, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        try
        {
            using var timeout = Deadline(cancellationToken);
            var answer = await Http.GetFromJsonAsync<JsonElement>($"{BaseUrl}/v1/calls/{callId}/sources", timeout.Token);
            return answer.GetProperty("sources").EnumerateArray().Select(source => source.GetInt32()).ToHashSet();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            logger.LogWarning(ex, "Could not ask the SFU which sources call {CallId} forwards", callId);
            return null;
        }
    }

    public async Task<GroupCallRecordingStartResult?> StartRecordingAsync(
        long callId,
        string? title = null,
        bool video = false,
        bool portrait = false,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        try
        {
            using var timeout = Deadline(cancellationToken);
            using var response = await Http.PostAsJsonAsync(
                $"{BaseUrl}/v1/calls/{callId}/record/start",
                new { title = title ?? string.Empty, video, portrait },
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("SFU start recording returned {StatusCode} for call {CallId}",
                    (int)response.StatusCode, callId);
                return null;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
            var recordingId = json.TryGetProperty("recording_id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(recordingId))
            {
                return null;
            }

            var startedAt = json.TryGetProperty("started_at", out var startedProp) ? startedProp.GetInt64() : 0L;
            var recTitle = json.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : title;
            return new GroupCallRecordingStartResult(recordingId, startedAt, recTitle);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Failed to start SFU recording for call {CallId}", callId);
            return null;
        }
    }

    public async Task<GroupCallRecordingStopResult?> StopRecordingAsync(
        long callId,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        try
        {
            using var timeout = Deadline(cancellationToken);
            using var response = await Http.PostAsync(
                $"{BaseUrl}/v1/calls/{callId}/record/stop",
                content: null,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("SFU stop recording returned {StatusCode} for call {CallId}",
                    (int)response.StatusCode, callId);
                return null;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
            var recordingId = json.TryGetProperty("recording_id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(recordingId))
            {
                return null;
            }

            var mimeType = json.TryGetProperty("mime_type", out var mimeProp) && !string.IsNullOrWhiteSpace(mimeProp.GetString())
                ? mimeProp.GetString()!
                : "audio/ogg";
            var duration = json.TryGetProperty("duration_seconds", out var durProp) ? durProp.GetInt32() : 0;
            var size = json.TryGetProperty("size", out var sizeProp) ? sizeProp.GetInt64() : 0L;
            var packets = json.TryGetProperty("packets", out var pktProp) ? pktProp.GetInt64() : 0L;
            var title = json.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
            var downloadPath = json.TryGetProperty("download_path", out var pathProp) ? pathProp.GetString() : null;
            return new GroupCallRecordingStopResult(recordingId, mimeType, duration, size, packets, title, downloadPath);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Failed to stop SFU recording for call {CallId}", callId);
            return null;
        }
    }

    public async Task<byte[]?> DownloadRecordingAsync(
        long callId,
        string recordingId,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(recordingId))
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, options.CurrentValue.GroupCallSfu?.TimeoutSeconds ?? 30)));
            using var response = await Http.GetAsync(
                $"{BaseUrl}/v1/calls/{callId}/record/{Uri.EscapeDataString(recordingId)}",
                cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("SFU download recording {RecordingId} returned {StatusCode} for call {CallId}",
                    recordingId, (int)response.StatusCode, callId);
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to download SFU recording {RecordingId} for call {CallId}", recordingId, callId);
            return null;
        }
    }

    public async Task DeleteRecordingAsync(
        long callId,
        string recordingId,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(recordingId))
        {
            return;
        }

        await SendDeleteAsync($"{BaseUrl}/v1/calls/{callId}/record/{Uri.EscapeDataString(recordingId)}", cancellationToken);
    }

    /// <summary>
    /// Releasing is best effort: the participant is gone from the call either way, and the SFU drops a
    /// connection that stops answering ICE on its own.
    /// </summary>
    private async Task SendDeleteAsync(string url, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            return;
        }

        try
        {
            using var timeout = Deadline(cancellationToken);
            using var response = await Http.DeleteAsync(url, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "SFU did not take {Url}", url);
        }
    }

    private CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.GroupCallSfu?.TimeoutSeconds ?? 5)));
        return cts;
    }
}
