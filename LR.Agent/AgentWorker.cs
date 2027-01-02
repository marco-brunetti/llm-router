using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using LR.Core.Agents;

namespace LR.Agent;

/// <summary>
/// The agent's main loop: enroll if needed, keep a WebSocket to the router open (reconnecting with
/// backoff), say hello, and dispatch whatever the router sends to the relay, the job runner or the
/// updater. Backends and jobs keep going while the connection is down, except when the node is
/// explicitly moved to another router (busy/approval handoff + clean offboarding).
/// </summary>
public sealed class AgentWorker : BackgroundService
{
    private readonly AgentConfig _config;
    private readonly AgentSession _session;
    private readonly WrapperRelay _relay;
    private readonly JobRunner _jobs;
    private readonly AgentOffboardingService _offboarding;
    private readonly AgentDirectBridge _directBridge;
    private readonly SelfUpdater _updater;
    private readonly ILogger<AgentWorker> _logger;
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _unloadedByWatchdog = new();
    private readonly object _offlineLogLock = new();
    private CancellationToken _stoppingToken;
    private CancellationTokenSource? _backoffCts;
    private string? _pendingOfflineUnloadLog;
    private bool _skipBackoff;

    public AgentWorker(
        AgentConfig config,
        AgentSession session,
        WrapperRelay relay,
        JobRunner jobs,
        AgentOffboardingService offboarding,
        AgentDirectBridge directBridge,
        SelfUpdater updater,
        ILogger<AgentWorker> logger)
    {
        _config = config;
        _session = session;
        _relay = relay;
        _jobs = jobs;
        _offboarding = offboarding;
        _directBridge = directBridge;
        _updater = updater;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _logger.LogInformation("LR agent {Version} ({Rid}) starting; router {Url}, data in {DataDir}.",
            AgentInfo.Version, AgentProtocol.CurrentRid(), _config.RouterUrl, _config.ResolvedDataDirectory);

        await _relay.RecoverAsync(stoppingToken);
        _ = RunDisconnectedWatchdogAsync(stoppingToken);
        _ = ProcessDirectRequestsAsync(stoppingToken);

        var backoff = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (HasPendingRouterChange())
                    await RunPendingRouterChangeAsync(stoppingToken);

                if (!_config.IsEnrolled)
                    await EnrollAsync(stoppingToken);

                await RunConnectionAsync(stoppingToken);
                backoff = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (AgentRejectedException ex)
            {
                _logger.LogError("The router refused this agent: {Reason}", ex.Message);
                if (ex.Unknown && !string.IsNullOrEmpty(_config.EnrollmentToken))
                {
                    _logger.LogInformation("Enrolling again with the configured enrollment token.");
                    _config.AgentId = null;
                    _config.Secret = null;
                    continue;
                }
                backoff = TimeSpan.FromMinutes(1);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Router connection failed: {Message}", ex.Message);
            }
            finally
            {
                _session.Detach();
            }

            if (stoppingToken.IsCancellationRequested) break;
            if (_skipBackoff)
            {
                _skipBackoff = false;
                backoff = TimeSpan.FromSeconds(2);
                continue;
            }
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                _backoffCts = delayCts;
                try { await Task.Delay(backoff, delayCts.Token); }
                catch (OperationCanceledException)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    if (delayCts.IsCancellationRequested)
                    {
                        backoff = TimeSpan.FromSeconds(2);
                        continue;
                    }
                }
                finally
                {
                    if (ReferenceEquals(_backoffCts, delayCts)) _backoffCts = null;
                }
            }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    private bool HasPendingRouterChange() =>
        !string.IsNullOrWhiteSpace(_config.PreviousRouterUrl)
        && !string.IsNullOrWhiteSpace(_config.EnrollmentToken)
        && !string.IsNullOrWhiteSpace(_config.RouterUrl);

    private async Task EnrollAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.EnrollmentToken))
            throw new AgentRejectedException("Not enrolled and no enrollment token configured — rerun the install command from the router's Agents page.", unknown: false);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var response = await http.PostAsJsonAsync(new Uri(new Uri(_config.RouterUrl), AgentProtocol.EnrollPath), new AgentEnrollRequest
        {
            EnrollmentToken = _config.EnrollmentToken,
            MachineId = _config.MachineId,
            Hostname = Environment.MachineName,
            Rid = AgentProtocol.CurrentRid(),
            PreferredAgentId = _config.PreferredAgentId,
        }, AgentProtocol.JsonOptions, ct);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AgentRejectedException("The enrollment token was rejected — copy a fresh install command from the router's Agents page.", unknown: false);
        response.EnsureSuccessStatusCode();

        var enrolled = await response.Content.ReadFromJsonAsync<AgentEnrollResponse>(AgentProtocol.JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty enrollment response.");
        _config.AgentId = enrolled.AgentId;
        _config.Secret = enrolled.Secret;
        _config.EnrollmentToken = null; // single-purpose: the agent's own secret takes over from here
        _config.PreviousRouterUrl = null;
        _config.PreviousRouterName = null;
        _config.Save();
        _logger.LogInformation("Enrolled with the router as '{Name}' ({AgentId}).", enrolled.Name, enrolled.AgentId);
    }

    private async Task RunConnectionAsync(CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _config.Secret);
        socket.Options.SetRequestHeader(AgentProtocol.AgentIdHeader, _config.AgentId!.Value.ToString());
        socket.Options.SetRequestHeader(AgentProtocol.ProtocolHeader, AgentProtocol.Version.ToString());
        socket.Options.CollectHttpResponseDetails = true;

        var uri = new UriBuilder(new Uri(new Uri(_config.RouterUrl), AgentProtocol.ConnectPath));
        uri.Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";

        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _session.TrackConnect(connectionCts);
        try
        {
            await socket.ConnectAsync(uri.Uri, connectionCts.Token);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            throw new AgentRejectedException("This agent isn't known to the router (it was deleted, or the router's database was reset).", unknown: true);
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            throw new AgentRejectedException("This agent is disabled on the router.", unknown: false);
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Conflict)
        {
            throw new AgentRejectedException("The router speaks a different agent protocol version — reinstall the agent from the router's Agents page.", unknown: false);
        }

        _logger.LogInformation("Connected to the router.");
        _session.Attach(socket, connectionCts);

        await _session.SendAsync(new AgentHelloMessage
        {
            Version = AgentInfo.Version,
            Rid = AgentProtocol.CurrentRid(),
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            Arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Hostname = Environment.MachineName,
            OsDescription = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            DataDirectory = _config.ResolvedDataDirectory,
            SystemInfo = SystemInfoCollector.Collect(_config.ResolvedDataDirectory, _relay.GetProcessHints()),
            Wrappers = _relay.Snapshot(),
            ActiveJobs = _jobs.ActiveJobIds(),
            SupportsHandoff = true,
            UnloadedWhileDisconnected = _unloadedByWatchdog.Keys.ToList(),
            DisconnectedModelUnloadMinutes = _config.DisconnectedModelUnloadMinutes,
            DirectPort = _config.DirectPort > 0 ? _config.DirectPort : null,
            DirectToken = _config.DirectToken,
        }, ct);

        Task? statusLoop = null;
        try
        {
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, connectionCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger.LogInformation("Router closed the connection: {Reason}", result.CloseStatusDescription);
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                AgentMessage? parsed;
                try { parsed = AgentProtocol.Deserialize(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Ignoring a message the agent couldn't parse (router newer than agent?).");
                    continue;
                }

                if (parsed is AgentWelcomeMessage welcome)
                {
                    _session.HuggingFaceToken = welcome.HuggingFaceToken;
                    _session.GitHubToken = welcome.GitHubToken;
                    if (!string.IsNullOrWhiteSpace(welcome.RouterName) && _config.RouterName != welcome.RouterName)
                    {
                        _config.RouterName = welcome.RouterName;
                        _config.Save();
                    }
                    _logger.LogInformation("Router welcomed this agent as '{Name}' ({Router}).", welcome.Name,
                        string.IsNullOrWhiteSpace(welcome.RouterName) ? _config.RouterUrl : welcome.RouterName);
                    _unloadedByWatchdog.Clear();
                    await FlushOfflineUnloadLogAsync(ct);
                    await _session.FlushCompletionsAsync(ct);
                    statusLoop ??= RunStatusLoopAsync(TimeSpan.FromSeconds(Math.Max(5, welcome.StatusIntervalSeconds)), connectionCts.Token);
                    continue;
                }

                // Wrapper frames are handled inline so each wrapper sees commands in the order the
                // router sent them. Attaching, updating and router handoff run in the background.
                if (parsed is AttachWrapperMessage or UpdateAgentMessage or AgentHandoffRequestMessage)
                    _ = DispatchAsync(parsed, ct);
                else if (parsed is not null)
                    await DispatchAsync(parsed, ct);
            }
        }
        catch (OperationCanceledException) when (connectionCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Reconnect requested after a router handoff/config change.
        }
        finally
        {
            connectionCts.Cancel();
            if (statusLoop is not null)
                try { await statusLoop; } catch { /* stopping */ }
            _session.Detach();
            if (socket.State == WebSocketState.Open)
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "agent reconnecting", CancellationToken.None); } catch { }
        }
    }

    private async Task DispatchAsync(AgentMessage message, CancellationToken ct)
    {
        try
        {
            switch (message)
            {
                case AttachWrapperMessage attach:
                    await _relay.AttachAsync(attach.InstanceId, attach.Launch, ct);
                    break;
                case WrapperFrameMessage frame:
                    await _relay.ForwardAsync(frame.InstanceId, frame.Frame, ct);
                    break;
                case AgentJobMessage job:
                    _jobs.Start(job);
                    break;
                case CancelJobMessage cancel:
                    _jobs.Cancel(cancel.JobId);
                    break;
                case CheckPathsMessage check:
                    await _session.SendAsync(new AgentPathsReport
                    {
                        RequestId = check.RequestId,
                        Paths = check.Paths.Select(JobRunner.Stat).ToList(),
                    }, ct);
                    break;
                case UpdateAgentMessage update:
                    await _updater.UpdateAsync(update, ct);
                    break;
                case RestartAgentMessage:
                    await _session.SendAsync(new AgentLogMessage { Message = "Restarting on the router's request." }, ct);
                    _updater.Restart();
                    break;
                case AgentHandoffRequestMessage handoff:
                    _ = Task.Run(() => HandleHandoffRequestAsync(handoff.HandoffCode, handoff.CurrentRouterName, _stoppingToken), CancellationToken.None);
                    break;
                case AgentRouterNameMessage name:
                    if (!string.IsNullOrWhiteSpace(name.Name) && _config.RouterName != name.Name)
                    {
                        _config.RouterName = name.Name;
                        _config.Save();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handling {Type} failed.", message.GetType().Name);
            await _session.SendAsync(new AgentLogMessage { Level = "error", Message = $"{message.GetType().Name} failed: {ex.Message}" }, ct);
        }
    }

    // ==================== HANDOFF / ROUTER SWITCH ====================

    /// <summary>Handoff started from the current router's dashboard (WebSocket still alive).</summary>
    private async Task HandleHandoffRequestAsync(string handoffCode, string? currentRouterName, CancellationToken ct)
    {
        if (!await _switchGate.WaitAsync(0, ct))
        {
            await SendStatusAsync("failed", null, null, "Another router move is already in progress.");
            return;
        }

        string? targetName = null;
        string? targetUrl = null;
        var detachingSent = false;
        try
        {
            var payload = AgentHandoffCodec.TryDecode(handoffCode);
            if (payload is null)
            {
                await SendStatusAsync("failed", null, null, "The handoff code is invalid.");
                return;
            }
            targetUrl = payload.Url.TrimEnd('/');
            targetName = payload.Name;
            var oldUrl = _config.RouterUrl.TrimEnd('/');
            var oldName = !string.IsNullOrWhiteSpace(currentRouterName)
                ? currentRouterName!
                : string.IsNullOrWhiteSpace(_config.RouterName) ? HostOf(oldUrl) : _config.RouterName!;
            var oldAgentId = _config.AgentId;
            var oldSecret = _config.Secret;

            await SendStatusAsync("requesting", targetName, targetUrl, $"Contacting {targetName}…");
            _logger.LogInformation("Move requested to {Target} ({Url}); contacting target.", targetName, targetUrl);
            var workload = await _offboarding.SnapshotWorkloadAsync(ct);
            var start = await StartClaimAsync(targetUrl, new AgentClaimStartRequest
            {
                HandoffCode = handoffCode.Trim(),
                MachineId = _config.MachineId,
                Hostname = Environment.MachineName,
                Rid = AgentProtocol.CurrentRid(),
                PreferredAgentId = _config.PreferredAgentId,
                CurrentRouter = new AgentRouterInfo { Name = oldName, Url = oldUrl },
                CurrentConnectionActive = _session.IsConnected,
                Workload = workload,
            }, ct);

            targetName = string.IsNullOrWhiteSpace(start.RouterName) ? targetName : start.RouterName!;
            if (IsRejectedState(start.State))
            {
                await SendStatusAsync("failed", targetName, targetUrl, start.Message ?? $"{targetName} rejected the request.");
                return;
            }

            if (IsBusyState(start.State))
            {
                await SendStatusAsync("busy", targetName, targetUrl,
                    $"Node is busy on {oldName}. Waiting for approval on {targetName}…");
                var poll = await WaitForClaimAsync(start, targetUrl, ct);
                if (!IsApprovedState(poll.State))
                {
                    await SendStatusAsync("failed", targetName, targetUrl,
                        poll.State == "expired" ? $"Approval on {targetName} timed out." : $"{targetName} declined the move.");
                    return;
                }
            }

            await SendStatusAsync("approved", targetName, targetUrl, $"{targetName} approved the move. Preparing to disconnect…");
            _logger.LogInformation("Move to {Target} approved; completing claim {ClaimId}.", targetName, start.ClaimId);
            var credentials = await CompleteClaimAsync(start.ClaimId, start.PollToken, targetUrl, ct);
            if (credentials is null)
            {
                await SendStatusAsync("failed", targetName, targetUrl, $"Could not finish enrollment on {targetName}.");
                return;
            }

            await SendStatusAsync("cleaning", targetName, targetUrl, $"Stopping local jobs and servers before leaving {oldName}…");
            await _session.SendAsync(new AgentDetachingMessage
            {
                TargetRouterName = targetName,
                TargetRouterUrl = targetUrl,
            }, ct);
            detachingSent = true;
            await Task.Delay(250, ct);

            _logger.LogInformation("Running clean offboarding before leaving {Old}.", oldName);
            AgentCleanupSummary summary;
            try
            {
                summary = await _offboarding.OffboardAsync($"Moving node from {oldName} to {targetName}", ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Clean offboarding failed; aborting router move.");
                await _session.SendAsync(new AgentDetachAbortedMessage { Reason = $"Cleanup failed: {ex.Message}" }, CancellationToken.None);
                await SendStatusAsync("failed", targetName, targetUrl, $"Cleanup failed: {ex.Message}");
                _jobs.ResumeJobs();
                return;
            }

            var sent = await _session.SendAsync(new AgentDetachedMessage
            {
                TargetRouterName = targetName,
                TargetRouterUrl = targetUrl,
                Summary = summary,
            }, CancellationToken.None);
            if (sent)
                await Task.Delay(250, CancellationToken.None);
            else
                await SendDetachNoticeAsync(oldUrl, oldAgentId, oldSecret, targetName, targetUrl, summary, CancellationToken.None);

            ApplyNewRouterConfig(targetUrl, targetName, credentials);
            _jobs.ResumeJobs();
            _session.ResetForRouterChange();
            _skipBackoff = true;
            RequestImmediateReconnect();
            _logger.LogInformation("Moved node to {Target} ({Url}).", targetName, targetUrl);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Router move failed.");
            await SendStatusAsync("failed", targetName, targetUrl, $"Move failed: {ex.Message}");
            if (detachingSent)
                await _session.SendAsync(new AgentDetachAbortedMessage { Reason = ex.Message }, CancellationToken.None);
            _jobs.ResumeJobs();
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>
    /// Reconnect/install command changed the configured router while the agent process was
    /// restarted. Contact the new router (busy/approval), clean up old wrappers, notify the old
    /// router over HTTP, then continue on the new config.
    /// </summary>
    private async Task RunPendingRouterChangeAsync(CancellationToken ct)
    {
        await _switchGate.WaitAsync(ct);
        var oldUrl = _config.PreviousRouterUrl!;
        var oldName = string.IsNullOrWhiteSpace(_config.PreviousRouterName) ? HostOf(oldUrl) : _config.PreviousRouterName!;
        var targetUrl = _config.RouterUrl.TrimEnd('/');
        var oldAgentId = _config.AgentId;
        var oldSecret = _config.Secret;
        try
        {
            var workload = await _offboarding.SnapshotWorkloadAsync(ct);
            var start = await StartClaimAsync(targetUrl, new AgentClaimStartRequest
            {
                EnrollmentToken = _config.EnrollmentToken,
                MachineId = _config.MachineId,
                Hostname = Environment.MachineName,
                Rid = AgentProtocol.CurrentRid(),
                PreferredAgentId = _config.PreferredAgentId,
                CurrentRouter = new AgentRouterInfo { Name = oldName, Url = oldUrl },
                CurrentConnectionActive = false,
                Workload = workload,
            }, ct);
            var targetName = string.IsNullOrWhiteSpace(start.RouterName) ? HostOf(targetUrl) : start.RouterName!;
            if (IsRejectedState(start.State))
            {
                _logger.LogWarning("New router rejected the node: {Message}", start.Message);
                RollbackPendingRouterChange();
                return;
            }
            if (IsBusyState(start.State))
            {
                _logger.LogInformation("Node is busy on {Old}; waiting for approval on {Target}…", oldName, targetName);
                var poll = await WaitForClaimAsync(start, targetUrl, ct);
                if (!IsApprovedState(poll.State))
                {
                    _logger.LogWarning("Move to {Target} was {State}; staying on {Old}.", targetName, poll.State, oldName);
                    RollbackPendingRouterChange();
                    return;
                }
            }

            var credentials = await CompleteClaimAsync(start.ClaimId, start.PollToken, targetUrl, ct);
            if (credentials is null)
            {
                RollbackPendingRouterChange();
                return;
            }

            _logger.LogInformation("Running clean offboarding before leaving {Old}.", oldName);
            AgentCleanupSummary summary;
            try
            {
                summary = await _offboarding.OffboardAsync($"Moving node from {oldName} to {targetName}", ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Clean offboarding failed; rolling back to {Old}.", oldName);
                _jobs.ResumeJobs();
                RollbackPendingRouterChange();
                return;
            }

            await SendDetachNoticeAsync(oldUrl, oldAgentId, oldSecret, targetName, targetUrl, summary, CancellationToken.None);
            ApplyNewRouterConfig(targetUrl, targetName, credentials);
            _jobs.ResumeJobs();
            _session.ResetForRouterChange();
            _logger.LogInformation("Switched node from {Old} to {Target} ({Url}).", oldName, targetName, targetUrl);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Router switch while starting failed; staying on {Old}.", oldName);
            _jobs.ResumeJobs();
            RollbackPendingRouterChange();
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private void RollbackPendingRouterChange()
    {
        if (!string.IsNullOrWhiteSpace(_config.PreviousRouterUrl))
        {
            _config.RouterUrl = _config.PreviousRouterUrl!;
            _config.RouterName = _config.PreviousRouterName;
        }
        _config.EnrollmentToken = null;
        _config.PreviousRouterUrl = null;
        _config.PreviousRouterName = null;
        _config.Save();
    }

    private void ApplyNewRouterConfig(string targetUrl, string targetName, AgentEnrollResponse credentials)
    {
        _config.RouterUrl = targetUrl.TrimEnd('/');
        _config.RouterName = targetName;
        _config.AgentId = credentials.AgentId;
        _config.Secret = credentials.Secret;
        _config.PreferredAgentId = credentials.AgentId;
        _config.EnrollmentToken = null;
        _config.PreviousRouterUrl = null;
        _config.PreviousRouterName = null;
        _config.Save();
    }

    private Task<bool> SendStatusAsync(string phase, string? targetName, string? targetUrl, string? message) =>
        _session.SendAsync(new AgentHandoffStatusMessage
        {
            Phase = phase,
            TargetName = targetName,
            TargetUrl = targetUrl,
            Message = message,
        });

    private static bool IsBusyState(string? state) =>
        string.Equals(state, "busy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "pending", StringComparison.OrdinalIgnoreCase);

    private static bool IsApprovedState(string? state) =>
        string.Equals(state, "approved", StringComparison.OrdinalIgnoreCase);

    private static bool IsRejectedState(string? state) =>
        string.Equals(state, "rejected", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase);

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    private static HttpClient CreateHttp() => new() { Timeout = TimeSpan.FromSeconds(20) };

    private async Task<AgentClaimStartResponse> StartClaimAsync(
        string targetUrl, AgentClaimStartRequest request, CancellationToken ct)
    {
        using var http = CreateHttp();
        var uri = new Uri(new Uri(targetUrl.TrimEnd('/')), AgentProtocol.ClaimStartPath);
        using var response = await http.PostAsJsonAsync(uri, request, AgentProtocol.JsonOptions, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        AgentClaimStartResponse? parsed = null;
        try { parsed = JsonSerializer.Deserialize<AgentClaimStartResponse>(text, AgentProtocol.JsonOptions); }
        catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(parsed?.Message ?? $"Receiving router returned HTTP {(int)response.StatusCode}.");
        return parsed ?? throw new InvalidOperationException("Empty claim response from the receiving router.");
    }

    private async Task<AgentClaimPollResponse> WaitForClaimAsync(
        AgentClaimStartResponse claim, string targetUrl, CancellationToken ct)
    {
        using var http = CreateHttp();
        var deadline = claim.ExpiresAt.ToUniversalTime();
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            try
            {
                var uri = new Uri(new Uri(targetUrl.TrimEnd('/')),
                    $"{AgentProtocol.ClaimBasePath}/{claim.ClaimId}?token={Uri.EscapeDataString(claim.PollToken)}");
                using var response = await http.GetAsync(uri, ct);
                if (!response.IsSuccessStatusCode) continue;
                var poll = await response.Content.ReadFromJsonAsync<AgentClaimPollResponse>(AgentProtocol.JsonOptions, ct);
                if (poll is not null && !IsBusyState(poll.State))
                    return poll;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogDebug(ex, "Claim poll transient failure; retrying.");
            }
        }
        return new AgentClaimPollResponse { State = "expired", ExpiresAt = claim.ExpiresAt };
    }

    private async Task<AgentEnrollResponse?> CompleteClaimAsync(
        Guid claimId, string pollToken, string targetUrl, CancellationToken ct)
    {
        using var http = CreateHttp();
        var uri = new Uri(new Uri(targetUrl.TrimEnd('/')),
            $"{AgentProtocol.ClaimBasePath}/{claimId}/complete?token={Uri.EscapeDataString(pollToken)}");
        using var response = await http.PostAsync(uri, content: null, ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<AgentEnrollResponse>(AgentProtocol.JsonOptions, ct);
    }

    private async Task SendDetachNoticeAsync(
        string oldUrl, Guid? oldAgentId, string? oldSecret,
        string targetName, string targetUrl, AgentCleanupSummary summary, CancellationToken ct)
    {
        if (oldAgentId is not { } agentId || string.IsNullOrWhiteSpace(oldSecret) || string.IsNullOrWhiteSpace(oldUrl))
            return;
        try
        {
            using var http = CreateHttp();
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", oldSecret);
            http.DefaultRequestHeaders.Add(AgentProtocol.AgentIdHeader, agentId.ToString());
            var uri = new Uri(new Uri(oldUrl.TrimEnd('/')), AgentProtocol.DetachNoticePath);
            using var response = await http.PostAsJsonAsync(uri, new AgentDetachNoticeRequest
            {
                TargetRouterName = targetName,
                TargetRouterUrl = targetUrl,
                Summary = summary,
            }, AgentProtocol.JsonOptions, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Old router did not accept detach notice: HTTP {Code}.", (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send detach notice to old router.");
        }
    }

    private void RequestImmediateReconnect()
    {
        _session.RequestReconnect();
        try { _backoffCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Processes takeover requests received directly on the LAN while the old main is unreachable.</summary>
    private async Task ProcessDirectRequestsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var code in _directBridge.ReadAllAsync(ct))
            {
                _logger.LogInformation("Processing direct router takeover request.");
                await HandleHandoffRequestAsync(code, null, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Direct takeover listener processing stopped unexpectedly.");
        }
    }

    /// <summary>
    /// Locally stops model servers/wrappers when the agent has had no router connection for the
    /// configured number of minutes. A reconnect cancels the pending unload; model files stay on disk.
    /// </summary>
    private async Task RunDisconnectedWatchdogAsync(CancellationToken ct)
    {
        DateTimeOffset? disconnectedSince = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var timeoutMinutes = _config.DisconnectedModelUnloadMinutes;
                    var timeout = timeoutMinutes > 0
                        ? TimeSpan.FromMinutes(timeoutMinutes)
                        : TimeSpan.Zero;
                    if (timeout <= TimeSpan.Zero || _session.IsConnected)
                    {
                        disconnectedSince = null;
                    }
                    else
                    {
                        var wrappers = _relay.Snapshot().Where(w => w.ServerRunning).ToList();
                        if (wrappers.Count == 0)
                        {
                            disconnectedSince = null;
                        }
                        else
                        {
                            disconnectedSince ??= DateTimeOffset.UtcNow;
                            if (DateTimeOffset.UtcNow - disconnectedSince.Value >= timeout)
                            {
                                foreach (var wrapper in wrappers)
                                    _unloadedByWatchdog[wrapper.InstanceId] = 0;
                                var summary = await _offboarding.UnloadModelsAsync(
                                    $"No contact with main for {timeout.TotalMinutes:0.#} minute(s)", ct);
                                var message = $"Unloaded {wrappers.Count} local model server(s) after {timeout.TotalMinutes:0.#} minute(s) without contact with the main: {summary.ToDisplayString()}";
                                lock (_offlineLogLock) _pendingOfflineUnloadLog = message;
                                _logger.LogWarning("{Message}", message);
                                disconnectedSince = null;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Disconnected model unload check failed; continuing.");
                }

                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            disconnectedSince = null;
        }
    }

    private async Task FlushOfflineUnloadLogAsync(CancellationToken ct)
    {
        string? message;
        lock (_offlineLogLock)
        {
            message = _pendingOfflineUnloadLog;
            _pendingOfflineUnloadLog = null;
        }
        if (!string.IsNullOrWhiteSpace(message))
            await _session.SendAsync(new AgentLogMessage { Level = "warning", Message = message }, ct);
    }

    private async Task RunStatusLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await _session.SendAsync(new AgentStatusMessage
            {
                SystemInfo = SystemInfoCollector.Collect(_config.ResolvedDataDirectory, _relay.GetProcessHints()),
            }, ct);
        }
    }
}

/// <summary>The router refused the agent's identity or enrollment.</summary>
public sealed class AgentRejectedException : Exception
{
    public AgentRejectedException(string message, bool unknown) : base(message) => Unknown = unknown;

    /// <summary>The router doesn't know this agent (as opposed to knowing and refusing it).</summary>
    public bool Unknown { get; }
}
