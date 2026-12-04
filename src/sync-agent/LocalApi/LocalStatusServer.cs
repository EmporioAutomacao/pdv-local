using Microsoft.Extensions.Options;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SyncAgent.Collectors;
using SyncAgent.Configuration;
using SyncAgent.Contracts;
using SyncAgent.Persistence;
using SyncAgent.Provisioning;
using SyncAgent.Runtime;
using SyncAgent.Update;

namespace SyncAgent.LocalApi;

public sealed class LocalStatusServer : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private const int MaxSetupFormBytes = 8192;
    private const int MaxConfigFormBytes = 16384;
    private const string DashboardPath = "/";
    private const string SetupPath = "/setup";
    private const string ConfigPath = "/config";
    private const string ConfigArpaPath = "/config/arpa";
    private const string ConfigArpaLojasPath = "/config/arpa/lojas";
    private const string ConfigArpaSyncLogPath = "/config/arpa/sync-log";
    private const string ConfigArpaResyncStatusPath = "/config/arpa/resync-status";
    private const string DeadLetterPath = "/dead-letter";
    private const string DeadLetterSummaryPath = "/dead-letter/summary";
    private const string DeadLetterResolvePath = "/dead-letter/resolve-superseded";
    private const string DeadLetterAutoPath = "/dead-letter/auto";
    private const string ConfigLocalDbPath = "/config/local-db";
    private const string ConfigLocalDbTestPath = "/config/local-db/test";
    private const string ConfigLocalDbRoutinePath = "/config/local-db/routine";
    private const string LogsPath = "/logs";
    private const string HelpPath = "/help";
    private const string StatusPath = "/status";

    private static readonly string[] PlaceholderErpUrls =
    {
        "https://localhost:5001",
        "http://127.0.0.1",
        "http://localhost",
    };

    private static readonly HashSet<string> TerminalActivationErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "activation_code_used",
        "activation_code_expired",
        "activation_code_revoked",
        "activation_code_not_found",
        "already_provisioned",
        "activation_code_required",
        "tenant_invalid",
    };

    private readonly ILogger<LocalStatusServer> _logger;
    private readonly IOptionsMonitor<SyncAgentOptions> _options;
    private readonly IOptionsMonitor<SyncAgentProvisioningOptions> _provisioningOptions;
    private readonly IOptionsMonitor<ArpaCollectorOptions> _arpaOptions;
    private readonly IOptionsMonitor<ErpSecurityOptions> _erpSecurityOptions;
    private readonly EffectiveSyncAgentConfigurationProvider _effectiveConfigProvider;
    private readonly ErpActivationClient _erpActivationClient;
    private readonly ArpaConnectionsStore _arpaConnectionsStore;
    private readonly ArpaCollectorSettingsStore _arpaSettingsStore;
    private readonly ErpDispatcherSettingsStore _erpDispatcherSettingsStore;
    private readonly ArpaLojaListClient _arpaLojaListClient;
    private readonly ArpaDdlRunner _arpaDdlRunner;

    // Serializa "ver se ha reenvio -> incrementar geracao -> gravar job": dois
    // cliques simultaneos nao incrementam a geracao duas vezes.
    private static readonly SemaphoreSlim ResyncStartLock = new(1, 1);

    // Um "Encerrar superados" por vez (clique duplo, outra aba).
    private static readonly SemaphoreSlim DeadLetterResolveLock = new(1, 1);
    private readonly SyncAgent.Heartbeat.ErpCompatibility _erpCompatibility;
    private readonly LocalDbMaintenanceRunner _localDbMaintenanceRunner;
    private readonly LocalSyncStore _localStore;
    private readonly ManualSyncSignal _manualSyncSignal;
    private readonly SyncAgentRuntimeState _runtimeState;
    private readonly ArpaSyncRunLog _arpaSyncRunLog;
    private readonly SelfUpdater _selfUpdater;
    private readonly UpdateProgressState _updateProgress;
    private readonly PendingUpdateConfirmationGate _pendingUpdateGate;
    private readonly ArpaConnectionBlocks _arpaConnectionBlocks;

    // Pre-preenchimento da tela /setup entre tentativas. A URL do ERP nao e segredo
    // e tambem e persistida em disco; o codigo de ativacao fica apenas aqui em
    // memoria e some no sucesso ou em erro terminal de codigo.
    private readonly object _setupHintLock = new();
    private string? _lastErpApiBaseUrlHint;
    private string? _pendingActivationCodeHint;

    public LocalStatusServer(
        ILogger<LocalStatusServer> logger,
        IOptionsMonitor<SyncAgentOptions> options,
        IOptionsMonitor<SyncAgentProvisioningOptions> provisioningOptions,
        IOptionsMonitor<ArpaCollectorOptions> arpaOptions,
        IOptionsMonitor<ErpSecurityOptions> erpSecurityOptions,
        EffectiveSyncAgentConfigurationProvider effectiveConfigProvider,
        ErpActivationClient erpActivationClient,
        ArpaConnectionsStore arpaConnectionsStore,
        ArpaCollectorSettingsStore arpaSettingsStore,
        ErpDispatcherSettingsStore erpDispatcherSettingsStore,
        ArpaLojaListClient arpaLojaListClient,
        ArpaDdlRunner arpaDdlRunner,
        SyncAgent.Heartbeat.ErpCompatibility erpCompatibility,
        LocalDbMaintenanceRunner localDbMaintenanceRunner,
        LocalSyncStore localStore,
        ManualSyncSignal manualSyncSignal,
        SyncAgentRuntimeState runtimeState,
        ArpaSyncRunLog arpaSyncRunLog,
        SelfUpdater selfUpdater,
        UpdateProgressState updateProgress,
        PendingUpdateConfirmationGate pendingUpdateGate,
        ArpaConnectionBlocks arpaConnectionBlocks)
    {
        _logger = logger;
        _options = options;
        _provisioningOptions = provisioningOptions;
        _arpaOptions = arpaOptions;
        _erpSecurityOptions = erpSecurityOptions;
        _effectiveConfigProvider = effectiveConfigProvider;
        _erpActivationClient = erpActivationClient;
        _arpaConnectionsStore = arpaConnectionsStore;
        _arpaSettingsStore = arpaSettingsStore;
        _erpDispatcherSettingsStore = erpDispatcherSettingsStore;
        _arpaLojaListClient = arpaLojaListClient;
        _arpaDdlRunner = arpaDdlRunner;
        _erpCompatibility = erpCompatibility;
        _localDbMaintenanceRunner = localDbMaintenanceRunner;
        _localStore = localStore;
        _manualSyncSignal = manualSyncSignal;
        _runtimeState = runtimeState;
        _arpaSyncRunLog = arpaSyncRunLog;
        _selfUpdater = selfUpdater;
        _updateProgress = updateProgress;
        _pendingUpdateGate = pendingUpdateGate;
        _arpaConnectionBlocks = arpaConnectionBlocks;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = new HttpListener();
        var prefix = $"http://127.0.0.1:{_options.CurrentValue.LocalStatusPort}/";
        listener.Prefixes.Add(prefix);

        listener.Start();
        _logger.LogInformation("Local status API listening on {Prefix}", prefix);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(stoppingToken);
                _ = Task.Run(() => HandleRequestAsync(context, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/")
            {
                await WriteDashboardAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/status")
            {
                await WriteStatusAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/setup")
            {
                await WriteSetupAsync(context.Response, null, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/setup/activate")
            {
                await HandleSetupActivationAsync(context, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigPath)
            {
                await WriteConfigIndexAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigArpaPath)
            {
                await WriteConfigArpaAsync(context.Response, context.Request.Url.Query, null, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigLocalDbPath)
            {
                await WriteConfigLocalDbAsync(context.Response, null, context.Request.Url.Query, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == ConfigLocalDbPath)
            {
                await HandleConfigLocalDbExecuteAsync(context, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == ConfigLocalDbRoutinePath)
            {
                await HandleConfigLocalDbRoutineAsync(context, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == ConfigLocalDbTestPath)
            {
                await HandleConfigLocalDbTestAsync(context, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigArpaLojasPath)
            {
                await HandleConfigArpaLojasAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.Url?.AbsolutePath is DeadLetterPath or DeadLetterSummaryPath or DeadLetterResolvePath or DeadLetterAutoPath)
            {
                await HandleDeadLetterAsync(context, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigArpaResyncStatusPath)
            {
                await HandleConfigArpaResyncStatusAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == ConfigArpaSyncLogPath)
            {
                var log = _arpaSyncRunLog.Snapshot();
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new
                    {
                        run_id = log.RunId,
                        running = log.Running,
                        started_at_utc = log.StartedAtUtc,
                        finished_at_utc = log.FinishedAtUtc,
                        trigger = log.Trigger,
                        lines = log.Lines.Select(l => new
                        {
                            at = l.AtUtc.ToLocalTime().ToString("HH:mm:ss"),
                            level = l.Level,
                            message = l.Message,
                        }),
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST"
                && context.Request.Url?.AbsolutePath is { } p
                && p.StartsWith("/config/arpa/", StringComparison.Ordinal))
            {
                await HandleConfigArpaPostAsync(context, p["/config/arpa/".Length..], cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/help")
            {
                await WriteHelpAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/logs")
            {
                await WriteLogsAsync(context.Response, cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/sync-now")
            {
                var accepted = _manualSyncSignal.TrySignal();

                await WriteJsonAsync(
                    context.Response,
                    accepted ? HttpStatusCode.Accepted : HttpStatusCode.Conflict,
                    new
                    {
                        accepted,
                        message = accepted
                            ? "Manual sync signal accepted."
                            : "Manual sync signal queue is full."
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/check-update")
            {
                var accepted = _manualSyncSignal.TrySignal();

                await WriteJsonAsync(
                    context.Response,
                    accepted ? HttpStatusCode.Accepted : HttpStatusCode.Conflict,
                    new
                    {
                        accepted,
                        message = accepted
                            ? "Verificacao de atualizacao solicitada. O agente consultara o ERP no proximo ciclo."
                            : "Ja existe uma sincronizacao em andamento. Tente novamente em instantes."
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/update-check")
            {
                var preview = await _selfUpdater.PreviewAvailableAsync(cancellationToken);
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new
                    {
                        current_version = preview.CurrentVersion,
                        packages = preview.Packages.Select(p => new
                        {
                            version = p.Version,
                            download_url = p.DownloadUrl,
                            release_notes = p.ReleaseNotes,
                            erp_minimo = p.ErpMinimo,
                            blocked = p.Blocked,
                            blocked_reason = p.BlockedReason,
                        }),
                        error = preview.Error,
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/update-now")
            {
                if (_updateProgress.IsInProgress)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.Conflict,
                        new { accepted = false, message = "Ja existe uma atualizacao em andamento." },
                        cancellationToken);
                    return;
                }

                string? targetVersion;
                try
                {
                    targetVersion = await ReadUpdateNowVersionAsync(context.Request, cancellationToken);
                }
                catch (InvalidOperationException ex)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.BadRequest,
                        new { accepted = false, message = ex.Message },
                        cancellationToken);
                    return;
                }

                if (string.IsNullOrWhiteSpace(targetVersion))
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.BadRequest,
                        new { accepted = false, message = "Corpo deve conter {\"version\": \"X.Y.Z\"} com a versao escolhida." },
                        cancellationToken);
                    return;
                }

                _ = Task.Run(() => _selfUpdater.CheckAndApplyVersionAsync(targetVersion, CancellationToken.None));

                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.Accepted,
                    new { accepted = true, message = $"Atualizacao para a versao {targetVersion} iniciada." },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/update-status")
            {
                var snapshot = _updateProgress.Snapshot();
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new
                    {
                        status = snapshot.Status.ToString(),
                        percent = snapshot.Percent,
                        message = snapshot.Message,
                        target_version = snapshot.TargetVersion,
                        error = snapshot.Error,
                        updated_at_utc = snapshot.UpdatedAtUtc
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/pending-update/confirm")
            {
                _ = Task.Run(() => _pendingUpdateGate.ConfirmNowAsync(CancellationToken.None));
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.Accepted,
                    new { accepted = true, message = "Atualizacao confirmada - aplicando agora." },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/pending-update/schedule")
            {
                DateTimeOffset? scheduledAt;
                try
                {
                    scheduledAt = await ReadScheduledAtAsync(context.Request, cancellationToken);
                }
                catch (InvalidOperationException ex)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.BadRequest,
                        new { accepted = false, message = ex.Message },
                        cancellationToken);
                    return;
                }

                if (scheduledAt is null || scheduledAt <= DateTimeOffset.UtcNow)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.BadRequest,
                        new { accepted = false, message = "Corpo deve conter {\"scheduled_at\": \"<ISO 8601 no futuro>\"}." },
                        cancellationToken);
                    return;
                }

                var scheduled = await _pendingUpdateGate.ScheduleAsync(scheduledAt.Value, cancellationToken);
                await WriteJsonAsync(
                    context.Response,
                    scheduled ? HttpStatusCode.Accepted : HttpStatusCode.Conflict,
                    new
                    {
                        accepted = scheduled,
                        message = scheduled
                            ? $"Atualizacao agendada para {scheduledAt.Value:yyyy-MM-dd HH:mm}."
                            : "Nao ha atualizacao pendente para agendar.",
                    },
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod == "POST" && context.Request.Url?.AbsolutePath == "/pdv-sales/reprocess")
            {
                await HandlePdvSaleReprocessAsync(context, cancellationToken);
                return;
            }

            await WriteJsonAsync(
                context.Response,
                HttpStatusCode.NotFound,
                new { error = "not_found" },
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local status API request failed.");

            if (context.Response.OutputStream.CanWrite)
            {
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.InternalServerError,
                    new { error = "internal_error" },
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Junta os avisos de configuracao ErpSecurity (sincrono, so le options) com
    /// o diagnostico de outbox_events_entity_type_check desatualizada (async,
    /// le pg_constraint) - consumido tanto pelo JSON de /status quanto pelo
    /// alerta no topo do dashboard. Ver LocalSyncStore.
    /// GetOutdatedEntityTypeCheckEntitiesAsync para o porque desse aviso nao
    /// virar um self-heal automatico.
    /// </summary>
    private async Task<IReadOnlyList<string>> BuildConfigWarningsAsync(CancellationToken cancellationToken)
    {
        var warnings = new List<string>(ErpSecurityConfigDiagnostics.EvaluateWarnings(
            _erpSecurityOptions.CurrentValue,
            _effectiveConfigProvider.GetCurrent().AccessToken));

        var outdatedEntityTypes = await _localStore.GetOutdatedEntityTypeCheckEntitiesAsync(cancellationToken);
        if (outdatedEntityTypes.Count > 0)
        {
            warnings.Add(
                $"O banco local esta com a lista de entity_type desatualizada (faltando: "
                + $"{string.Join(", ", outdatedEntityTypes)}) - a sincronizacao dessas entidades vai falhar "
                + "com o erro 23514 'outbox_events_entity_type_check'. Rode a rotina 'Corrigir "
                + $"outbox_events_entity_type_check' em {ConfigLocalDbPath}?routine=fix_entity_type_check "
                + "(Configuracoes > Manutencao do banco local).");
        }

        warnings.AddRange(_arpaConnectionBlocks.Snapshot.Select(b => b.Reason));
        warnings.AddRange(_arpaConnectionBlocks.WarningsSnapshot.Select(b => b.Reason));

        return warnings;
    }

    private async Task WriteStatusAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var effectiveOptions = _effectiveConfigProvider.GetCurrent();
        var storeStatus = await _localStore.GetStatusAsync(cancellationToken);
        var runtimeState = _runtimeState.Snapshot;
        var configWarnings = await BuildConfigWarningsAsync(cancellationToken);
        var pendingUpdateConfirmation = _pendingUpdateGate.CurrentView;

        await WriteJsonAsync(
            response,
            HttpStatusCode.OK,
            new
            {
                status = "ok",
                pending_update_confirmation = pendingUpdateConfirmation is null
                    ? null
                    : new
                    {
                        version = pendingUpdateConfirmation.Version,
                        release_notes = pendingUpdateConfirmation.ReleaseNotes,
                        deadline_at_utc = pendingUpdateConfirmation.DeadlineAtUtc,
                        scheduled_at_utc = pendingUpdateConfirmation.ScheduledAtUtc,
                        awaiting_choice = true,
                    },
                timestamp_utc = DateTimeOffset.UtcNow,
                config_warnings = configWarnings,
                arpa_blocked_connections = _arpaConnectionBlocks.Snapshot.Select(b => new
                {
                    connection_id = b.ConnectionId,
                    connection_name = b.ConnectionName,
                    reason = b.Reason,
                    kinds = b.Kinds.ToString(),
                }),
                arpa_connection_warnings = _arpaConnectionBlocks.WarningsSnapshot.Select(b => new
                {
                    connection_id = b.ConnectionId,
                    connection_name = b.ConnectionName,
                    reason = b.Reason,
                }),
                provisioning_enabled = effectiveOptions.IsProvisioningEnabled,
                provisioned = effectiveOptions.IsProvisioned,
                needs_reactivation = effectiveOptions.NeedsReactivation,
                license_state = effectiveOptions.LicenseState.ToString().ToLowerInvariant(),
                license_blocked_since_utc = effectiveOptions.LicenseBlockedSinceUtc,
                license_grace_ends_at_utc = effectiveOptions.LicenseGraceEndsAtUtc,
                instance_id = effectiveOptions.InstanceId,
                erp_tenant_id = effectiveOptions.TenantId,
                erp_api_base_url = effectiveOptions.ErpApiBaseUrl,
                agent_version = effectiveOptions.AgentVersion,
                database = storeStatus.DatabaseName,
                pgvector_version = storeStatus.PgVectorVersion,
                pending_outbox_events = storeStatus.PendingOutboxEvents,
                dead_letter_events = storeStatus.DeadLetterEvents,
                oldest_pending_age_seconds = storeStatus.OldestPendingAgeSeconds,
                last_heartbeat_at_utc = storeStatus.LastHeartbeatAtUtc,
                last_heartbeat_succeeded = storeStatus.LastHeartbeatSucceeded,
                last_heartbeat_connectivity = storeStatus.LastHeartbeatConnectivity,
                last_reconciliation_id = storeStatus.LastReconciliationId,
                last_reconciliation_status = storeStatus.LastReconciliationStatus,
                last_reconciliation_completed_at_utc = storeStatus.LastReconciliationCompletedAtUtc,
                last_reconciliation_summary = storeStatus.LastReconciliationSummary,
                pdv_sales_summary = storeStatus.PdvSalesSummary,
                runtime_status = runtimeState.CurrentStatus,
                last_cycle_completed_at_utc = runtimeState.LastCycleCompletedAtUtc,
                last_cycle_trigger = runtimeState.LastCycleTrigger,
                last_error = runtimeState.LastError
            },
            cancellationToken);
    }

    private async Task WriteDashboardAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var effectiveOptions = _effectiveConfigProvider.GetCurrent();
        var storeStatus = await _localStore.GetStatusAsync(cancellationToken);
        var rejectedSales = await _localStore.GetRejectedPdvSalesAsync(20, cancellationToken);
        var runtimeState = _runtimeState.Snapshot;
        var activationStatus = effectiveOptions.NeedsReactivation
            ? "reconexao_necessaria"
            : effectiveOptions.IsProvisioned ? "provisioned" : "not_provisioned";
        var activationClass = effectiveOptions.IsProvisioned && !effectiveOptions.NeedsReactivation ? "ok" : "warn";
        var rejectedSalesHtml = BuildRejectedSalesHtml(rejectedSales);
        var configWarnings = await BuildConfigWarningsAsync(cancellationToken);
        var configWarningsHtml = BuildConfigWarningsHtml(configWarnings, DependencyReasonToConnection());

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta http-equiv="refresh" content="15">
              <title>AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                .muted { color: #64748b; margin-top: 0; }
                {{BaseStyles}}
                .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; margin-top: 24px; }
                .card { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 16px; }
                .label { color: #64748b; font-size: 13px; margin-bottom: 8px; }
                .value { font-size: 20px; font-weight: 600; overflow-wrap: anywhere; }
                .ok { color: #047857; }
                .warn { color: #b45309; }
                button { margin-top: 24px; padding: 10px 14px; border: 0; border-radius: 6px; background: #2563eb; color: white; cursor: pointer; }
                button:hover { background: #1d4ed8; }
                .inline-button { margin: 0; padding: 7px 10px; font-size: 12px; }
                table { width: 100%; border-collapse: collapse; }
                th, td { border-bottom: 1px solid #e2e8f0; padding: 8px; text-align: left; vertical-align: top; font-size: 14px; }
                th { color: #475569; font-size: 13px; }
                pre { background: #0f172a; color: #e2e8f0; border-radius: 8px; padding: 16px; overflow: auto; }
                .message { border-radius: 8px; padding: 12px; margin: 16px 0; font-weight: 600; }
                .warnbox { background: #fef3c7; color: #92400e; }
              </style>
            </head>
            <body>
              <main>
                <h1>AraraSuite Sync</h1>
                <p class="muted">Dashboard local. Atualiza automaticamente a cada 15 segundos.</p>
                {{LocalNavHtml(DashboardPath)}}
                {{configWarningsHtml}}
                <div class="grid">
                  <section class="card"><div class="label">Status</div><div class="value ok">{{Html(runtimeState.CurrentStatus)}}</div></section>
                  <section class="card"><div class="label">Ativacao</div><div class="value {{activationClass}}">{{Html(activationStatus)}}</div></section>
                  <section class="card"><div class="label">Tenant ERP</div><div class="value">{{Html(effectiveOptions.TenantId)}}</div></section>
                  <section class="card"><div class="label">Instalacao</div><div class="value">{{Html(effectiveOptions.InstanceId)}}</div></section>
                  <section class="card"><div class="label">Pendentes</div><div class="value">{{storeStatus.PendingOutboxEvents}}</div></section>
                  <section class="card"><div class="label">Dead-letter</div><div class="value warn"><a href="/dead-letter">{{storeStatus.DeadLetterEvents}}</a></div></section>
                  <section class="card"><div class="label">Vendas PDV pendentes</div><div class="value">{{ReadJsonLong(storeStatus.PdvSalesSummary, "pending_sync")}}</div></section>
                  <section class="card"><div class="label">Vendas PDV enviadas</div><div class="value">{{ReadJsonLong(storeStatus.PdvSalesSummary, "sent")}}</div></section>
                  <section class="card"><div class="label">Vendas PDV aceitas</div><div class="value ok">{{ReadJsonLong(storeStatus.PdvSalesSummary, "accepted")}}</div></section>
                  <section class="card"><div class="label">Vendas PDV rejeitadas</div><div class="value warn">{{ReadJsonLong(storeStatus.PdvSalesSummary, "rejected")}}</div></section>
                  <section class="card"><div class="label">Heartbeat</div><div class="value">{{Html(FormatHeartbeat(storeStatus))}}</div></section>
                  <section class="card"><div class="label">Reconciliacao</div><div class="value">{{Html(FormatReconciliation(storeStatus))}}</div></section>
                  <section class="card"><div class="label">Evento mais antigo</div><div class="value">{{storeStatus.OldestPendingAgeSeconds}}s</div></section>
                  <section class="card"><div class="label">pgvector</div><div class="value">{{Html(storeStatus.PgVectorVersion)}}</div></section>
                  <section class="card"><div class="label">Ultimo ciclo</div><div class="value">{{Html(runtimeState.LastCycleTrigger ?? "-")}}</div></section>
                  <section class="card"><div class="label">Ultimo erro</div><div class="value warn">{{Html(runtimeState.LastError ?? "-")}}</div></section>
                </div>
                <section class="card" style="margin-top: 12px;">
                  <div class="label">Resumo da ultima reconciliacao</div>
                  <pre>{{Html(storeStatus.LastReconciliationSummary.ToJsonString(JsonOptions))}}</pre>
                </section>
                {{rejectedSalesHtml}}
                <button onclick="fetch('/sync-now', { method: 'POST' }).then(() => location.reload())">Sincronizar agora</button>
              </main>
            </body>
            </html>
            """;

        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/html; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private async Task WriteHelpAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var effectiveOptions = _effectiveConfigProvider.GetCurrent();
        var storeStatus = await _localStore.GetStatusAsync(cancellationToken);
        var runtimeState = _runtimeState.Snapshot;

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Ajuda - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; line-height: 1.5; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                h2 { margin-top: 28px; font-size: 20px; }
                h3 { margin-top: 20px; font-size: 16px; }
                {{BaseStyles}}
                .muted { color: #64748b; margin-top: 0; }
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 12px; }
                .label { color: #64748b; font-size: 13px; }
                .value { font-weight: 600; overflow-wrap: anywhere; }
                code { background: #e2e8f0; border-radius: 4px; padding: 2px 5px; }
                pre { background: #0f172a; color: #e2e8f0; border-radius: 8px; padding: 14px; overflow: auto; }
                table { width: 100%; border-collapse: collapse; background: white; }
                th, td { border-bottom: 1px solid #e2e8f0; padding: 10px; text-align: left; vertical-align: top; }
                th { color: #475569; font-size: 13px; }
                .ok { color: #047857; }
                .warn { color: #b45309; }
              </style>
            </head>
            <body>
              <main>
                <h1>Ajuda do Sync Agent</h1>
                <p class="muted">Guia operacional local para diagnostico e suporte em campo.</p>
                {{LocalNavHtml(HelpPath)}}

                <section class="panel">
                  <h2>Resumo desta instalacao</h2>
                  <div class="grid">
                    <div><div class="label">Instalacao</div><div class="value">{{Html(effectiveOptions.InstanceId)}}</div></div>
                    <div><div class="label">Tenant ERP</div><div class="value">{{Html(effectiveOptions.TenantId)}}</div></div>
                    <div><div class="label">ERP API</div><div class="value">{{Html(effectiveOptions.ErpApiBaseUrl)}}</div></div>
                    <div><div class="label">Versao</div><div class="value">{{Html(options.AgentVersion)}}</div></div>
                    <div><div class="label">Status runtime</div><div class="value ok">{{Html(runtimeState.CurrentStatus)}}</div></div>
                    <div><div class="label">Pendentes</div><div class="value">{{storeStatus.PendingOutboxEvents}}</div></div>
                    <div><div class="label">Dead-letter</div><div class="value warn"><a href="/dead-letter">{{storeStatus.DeadLetterEvents}}</a></div></div>
                    <div><div class="label">Vendas PDV aceitas</div><div class="value ok">{{ReadJsonLong(storeStatus.PdvSalesSummary, "accepted")}}</div></div>
                    <div><div class="label">Vendas PDV rejeitadas</div><div class="value warn">{{ReadJsonLong(storeStatus.PdvSalesSummary, "rejected")}}</div></div>
                    <div><div class="label">Heartbeat</div><div class="value">{{Html(FormatHeartbeat(storeStatus))}}</div></div>
                    <div><div class="label">Reconciliacao</div><div class="value">{{Html(FormatReconciliation(storeStatus))}}</div></div>
                  </div>
                </section>

                <section class="panel">
                  <h2>Como validar rapidamente</h2>
                  <pre>Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/status" -Method Get
            Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/sync-now" -Method Post
            Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/check-update" -Method Post
            Get-Service "AraraSuiteSync"</pre>
                </section>

                <section class="panel">
                  <h2>Ativacao com o ERP e erros comuns</h2>
                  <p>A ativacao e feita em <a href="/setup">/setup</a>: informe a <strong>URL do ERP</strong> (ex.: <code>https://cliente.ararasuite.com.br</code>) e o <strong>codigo de ativacao</strong> gerado no ERP em <em>API de Sincronizacao &gt; Codigos de Ativacao &gt; Gerar</em>. O codigo e de uso unico e validade curta.</p>
                  <table>
                    <tr><th>Mensagem / code</th><th>Causa</th><th>Correcao</th></tr>
                    <tr><td><code>Aguardando ativacao com o ERP</code> (<code>not_provisioned</code>)</td><td>Estado normal antes de ativar.</td><td>Concluir a ativacao em <a href="/setup">/setup</a>.</td></tr>
                    <tr><td><code>Configure o ID do cliente no CP...</code> (na tela do ERP)</td><td>O ERP nao tem o vinculo com o Control Plane.</td><td>No CP, botao <strong>Aplicar Configuracoes</strong> no cliente. Requer imagem ERP &ge; 0.0.94.</td></tr>
                    <tr><td><code>invalid_response</code> — "must use HTTPS outside local development"</td><td>ERP antigo atras do proxy devolvia <code>http://</code> na URL da API.</td><td>Atualizar o ERP para &ge; 0.0.96. O codigo ja foi consumido: no ERP, apagar a instalacao orfa e gerar um novo.</td></tr>
                    <tr><td><code>activation_code_used</code></td><td>Codigo ja consumido (tentativa anterior, ou envio duplo do formulario).</td><td>Gerar novo. Se sobrou instalacao orfa (Visto por ultimo vazio) no ERP e for reusar o mesmo instance_id, apaga-la antes.</td></tr>
                    <tr><td><code>activation_code_expired</code> / <code>activation_code_revoked</code></td><td>Codigo fora da validade ou revogado.</td><td>Gerar um novo e usar em seguida.</td></tr>
                    <tr><td><code>activation_code_not_found</code></td><td>Codigo incompleto, ou URL do ERP aponta para outro cliente.</td><td>Conferir o codigo inteiro e a URL do ERP.</td></tr>
                    <tr><td><code>invalid_erp_url</code></td><td>URL nao e <code>https://</code> fora de localhost, ou malformada.</td><td>Corrigir a URL (fora da rede local exige HTTPS).</td></tr>
                    <tr><td><code>erp_unreachable</code> / <code>activation_timeout</code></td><td>A maquina nao alcanca o ERP (rede, firewall, DNS, URL errada) ou ele nao respondeu a tempo.</td><td>Testar <code>curl</code>/navegador ate a URL do ERP a partir desta maquina.</td></tr>
                    <tr><td><code>tenant_invalid</code></td><td>Codigo gerado antes do CP resolver o cliente.</td><td>No CP, Aplicar Configuracoes; depois gerar novo codigo.</td></tr>
                    <tr><td><code>http_404</code> / <code>http_5xx</code></td><td>Rota <code>/v1/sync/...</code> ausente nesse dominio, ou ERP com erro.</td><td>Conferir se a URL e a do ERP do cliente e se ele esta no ar.</td></tr>
                    <tr><td><code>Client certificate is required</code> (apos ativar, <code>runtime_status=degraded</code>; ou popup "Configuracao de seguranca desta instalacao esta incompleta" no botao <strong>Atualizar App</strong> da bandeja, a partir de 1.6.30 - antes disso aparecia como <code>500</code> generico e sem contexto; a partir de 1.6.31 tambem aparece <strong>antes</strong> de qualquer falha real, direto no <code>config_warnings</code> de <a href="/status">/status</a> e num aviso no topo desta pagina)</td><td><code>ErpSecurity:RequireMutualTls=true</code> mas o ERP nao exige certificado cliente (ou nenhum <code>ClientCertificateThumbprint</code>/<code>ClientCertificatePath</code> foi provisionado nesta maquina) - inclusive o proprio <code>appsettings.json</code> padrao do instalador ja vem assim, entao qualquer instalacao que pule o script de certificado nasce com esse aviso.</td><td>No <code>appsettings.json</code> do agente (editor <strong>elevado</strong> - gravar em <code>C:\Program Files\...</code> sem elevacao falha silenciosamente e a edicao nao pega), <code>"RequireMutualTls": false</code> na secao <code>ErpSecurity</code> se este cliente nao usa mTLS, e reiniciar <code>AraraSuiteSync</code>. Confirme com <code>Invoke-RestMethod http://127.0.0.1:47891/status</code> - <code>config_warnings</code> deve ficar vazio.</td></tr>
                    <tr><td><code>23505 ... operators_login_key</code> (import de operadores)</td><td>Banco local reaproveitado entre clientes diferentes.</td><td>Agente &ge; 1.3.1 (import resiliente). Instalacao nova nao apresenta isso.</td></tr>
                  </table>
                  <p style="margin-top:10px;">Reativar uma instalacao ja ativada: parar o servico, apagar <code>C:\Program Files\AraraSuite.com.br\Sync\Secrets\sync-agent-provisioning.dpapi</code>, reiniciar e ativar de novo em <a href="/setup">/setup</a>.</p>
                </section>

                <section class="panel">
                  <h2>O que cada indicador significa</h2>
                  <table>
                    <tr><th>Indicador</th><th>Significado</th><th>Acao sugerida</th></tr>
                    <tr><td><code>runtime_status</code></td><td>Estado atual do Worker.</td><td>Se estiver <code>degraded</code>, consulte <code>last_error</code> em <a href="/status">/status</a>.</td></tr>
                    <tr><td><code>pending_outbox_events</code></td><td>Eventos ainda nao confirmados pelo ERP.</td><td>Se crescer continuamente, validar internet, token, certificado e endpoint ERP.</td></tr>
                    <tr><td><code>dead_letter_events</code></td><td>Eventos recusados pelo ERP que ainda nao foram superados (nao sao reenviados automaticamente).</td><td>Abrir a tela <a href="/dead-letter">Dead-letter</a>: ver o motivo por tipo e encerrar os ja superados por um envio posterior aceito (1.6.59+). Os que sobram exigem corrigir a causa e reenviar.</td></tr>
                    <tr><td><code>oldest_pending_age_seconds</code></td><td>Idade do evento pendente mais antigo.</td><td>Se ultrapassar o SLA operacional, investigar conectividade e resposta do ERP.</td></tr>
                    <tr><td><code>last_heartbeat_succeeded</code></td><td>Resultado do ultimo heartbeat para o ERP.</td><td>Se falhar, validar autenticacao e disponibilidade da API ERP.</td></tr>
                    <tr><td><code>last_reconciliation_summary</code></td><td>Resumo local da janela reconciliada nas ultimas 24h.</td><td>Use para localizar crescimento de pendentes, rejeicoes e dead-letter por entidade.</td></tr>
                    <tr><td><code>pdv_sales_summary</code></td><td>Contagem das vendas PDV por status local: <code>pending_sync</code>, <code>sent</code>, <code>accepted</code>, <code>rejected</code>.</td><td><code>rejected</code> exige analise do dead-letter; <code>sent</code> prolongado indica envio ainda nao confirmado.</td></tr>
                    <tr><td><code>config_warnings</code></td><td>Inconsistencias detectadas na propria configuracao <code>ErpSecurity</code> (ex.: <code>RequireMutualTls</code> sem certificado provisionado) - checado a cada requisicao de <code>/status</code>, sem precisar de nenhuma chamada real ao ERP ter falhado primeiro (a partir de 1.6.31). A partir de 1.6.38 tambem inclui a constraint <code>outbox_events_entity_type_check</code> desatualizada (le <code>pg_constraint</code> diretamente, sem precisar do erro 23514 acontecer primeiro).</td><td>Lista vazia = nada a corrigir. Nao-vazia: seguir a instrucao de cada item (tambem aparece como aviso no topo do dashboard, com link direto pra rotina de correcao quando aplicavel).</td></tr>
                  </table>
                </section>

                <section class="panel">
                  <h2>Fluxo de sincronizacao</h2>
                  <pre>Arpa local -> Collector -> Normalizers -> Outbox PostgreSQL -> Dispatcher HTTPS -> ERP Sync API</pre>
                  <p>O agente nunca precisa receber conexoes de entrada da internet. Toda comunicacao normal e de saida para o ERP.</p>
                  <p><strong>Coletor Arpa</strong> (quando habilitado): le as views <code>sync_export.{produtos,clientes,estoque,vendas,financeiro,compras,cobranca,plano_historico}</code> no(s) banco(s) Arpa Control do cliente, com um usuario <em>read-only</em>. As conexoes sao configuradas em <a href="/config/arpa">Configuracoes &rsaquo; Arpa</a> (uma por Loja/Estoque do ERP; toggles por entidade; botoes de Testar, Preparar views e Criar usuario read-only). O proprio botao <strong>Ativar/Desativar coletor</strong> nessa tela liga e desliga a coleta sem editar arquivo nem reiniciar o servico. O campo <strong>Loja/Estoque</strong> puxa a lista de Lojas cadastradas no ERP (a partir de 1.6.2) e recusa vincular a mesma Loja em duas conexoes. O botao <strong>Sincronizar</strong> abre um log ao vivo do que esta sendo lido/enviado por entidade (a partir de 1.6.6), com etapas e barra de acompanhamento do envio (a partir de 1.6.14). O botao <strong>Sincronizar tudo</strong> zera os marcadores e reenvia dessa conexao ao ERP (a partir de 1.6.13); a partir de 1.6.25 um seletor ao lado escolhe o <strong>periodo</strong> (tudo / ultimos 3 meses / ultimo dia / data especifica) em vez de sempre reenviar o historico inteiro. A partir de 1.6.59, a data especifica tem <strong>inicio e fim</strong>, o reenvio le o periodo com marcador proprio (sem mexer no da coleta normal) e a conexao <strong>nao aceita outro Sincronizar tudo</strong> enquanto o anterior estiver lendo do Arpa ou com eventos pendentes de envio ao ERP (botao <strong>Cancelar reenvio</strong> destrava). Na mesma versao, a tela <a href="/dead-letter">Dead-letter</a> mostra os eventos recusados por tipo e motivo e encerra (status <code>resolved</code>, sem apagar) os ja superados por um envio posterior aceito pelo ERP, com encerramento automatico opcional. A partir de 1.6.36, os dois botoes ganham checkboxes de <strong>tipo de entidade</strong> (produtos, vendas, financeiro etc.) — "Sincronizar" le um painel global de selecao valido para o proximo ciclo (sem mexer em watermark nem nos toggles da conexao), "Sincronizar tudo" tem seu proprio grupo por linha (so as entidades marcadas tem o watermark tocado); nesse mesmo release o painel <strong>Envio ao ERP</strong> passa a deixar o tamanho do lote de envio (<code>ErpDispatcher:BatchSize</code>, padrao 1000, antes 50 fixo) editavel direto na tela, sem reiniciar o servico. Vendas/financeiro/cobranca tem um fallback dinamico para schemas Arpa fora do padrao fixo original (a partir de 1.6.17). Produtos exportam <strong>unidade de medida</strong> quando o Arpa tiver a coluna (contrato Sync 2.13.0, a partir de 1.6.24). Erros comuns no log <code>SyncAgent.Collectors.ArpaCollector</code>:</p>
                  <table>
                    <tr><th>Erro</th><th>Causa</th><th>Correcao</th></tr>
                    <tr><td><code>42P01: relation "sync_export.produtos" does not exist</code></td><td>As views <code>sync_export</code> nunca foram criadas nesse banco Arpa.</td><td>DBA cria o schema/views (<code>infra/arpa/apply-arpa-sync-export-views.ps1</code>, geradas do diagnostico do schema real) + grants read-only.</td></tr>
                    <tr><td><code>42501: permission denied for relation ...</code></td><td>Usuario read-only do agente sem <code>GRANT SELECT</code> nas views.</td><td>Aplicar os grants de <code>sync-export-readonly-user-*.template.sql</code>.</td></tr>
                    <tr><td><code>42703: column "..." does not exist</code></td><td>A view <code>sync_export</code> referencia colunas que nao existem no Arpa daquele cliente.</td><td>Regenerar a view do diagnostico real do schema.</td></tr>
                    <tr><td><code>PAUSADA - ... precisa de "Preparar views"</code> (aviso no topo e selo <em>&#9888; Preparar views</em> na conexao)</td><td>As views <code>sync_export</code> do banco Arpa estao numa versao anterior a do script deste agente (marca <code>ararasuite:sync_export_versao</code> no schema <code>sync_export</code>; views criadas a mao nao tem a marca). Com o ERP ja compativel (0.0.164+) a coleta da conexao fica pausada ate preparar e retoma de onde parou. Com o ERP antigo e so aviso: continua no formato atual.</td><td>Atualize o ERP (se o aviso pedir) e use <strong>Preparar views sync_export</strong> em <a href="/config/arpa">Configuracoes &rsaquo; Arpa</a> &rsaquo; Editar &rsaquo; Preparar banco Arpa (credencial DBA). Depois, se aparecer, a rotina "Corrigir outbox_events_entity_type_check".</td></tr>
                    <tr><td><code>23514: viola a restricao de verificacao "outbox_events_entity_type_check"</code></td><td>Instalacao criada antes do agente suportar esse <code>entity_type</code> (tipicamente <code>cobranca</code>/<code>plano_historico</code>) - a view Arpa ate le certo, mas o banco local recusa o INSERT.</td><td>Rodar a rotina <strong>"Corrigir outbox_events_entity_type_check"</strong> em <a href="/config/local-db">Configuracoes &rsaquo; Manutencao do banco local</a> (a partir de 1.6.20).</td></tr>
                  </table>
                  <p>Se o cliente <strong>nao usa Arpa Control</strong>, o coletor deve ficar desativado (botao <strong>Desativar coletor</strong> em <a href="/config/arpa">Configuracoes &rsaquo; Arpa</a>; ou <code>ArpaCollector:Enabled=false</code> no <code>appsettings.json</code> quando o botao nunca foi usado). A partir de 1.3.3 uma entidade Arpa quebrada e <strong>pulada</strong> e nao derruba o ciclo (heartbeat / vendas PDV / dispatcher continuam). A partir de 1.4.0 o agente suporta varias conexoes Arpa, geridas localmente na aba Configuracoes.</p>
                </section>

                <section class="panel">
                  <h2>Manutencao do banco local</h2>
                  <p>A partir de 1.6.20, <a href="/config/local-db">Configuracoes &rsaquo; Manutencao do banco local</a> roda reparos de schema no Postgres <strong>local</strong> do agente (nao no Arpa) - o runtime conecta com um usuario so-DML de proposito, sem <code>ALTER TABLE</code>, entao reparos exigem essa via administrativa em vez de <code>psql</code> direto na maquina. <strong>Testar conexao</strong> confere usuario/senha do admin Postgres local (sugestao do instalador: <code>postgres</code>) sem efeito nenhum; <strong>rotinas conhecidas</strong> (dropdown) executam reparos ja catalogados com um clique, sem copiar/colar SQL; o campo de <strong>SQL livre</strong> cobre casos ainda nao catalogados. A credencial e usada uma vez e nunca e gravada.</p>
                  <p>Erros comuns que exigem essa tela (o runtime nunca consegue corrigir sozinho - so-DML de proposito, por seguranca):</p>
                  <table>
                    <tr><th>Erro</th><th>Causa</th><th>Correcao</th></tr>
                    <tr><td><code>23514: viola a restricao de verificacao "outbox_events_entity_type_check"</code></td><td>Instalacao atualizada antes do agente suportar esse <code>entity_type</code> (ex.: <code>compra</code>, <code>cobranca</code>, <code>plano_historico</code>) - a view Arpa ate le certo, mas o banco local recusa o INSERT. A partir de 1.6.38 esse problema aparece sozinho em <code>config_warnings</code>/no topo do dashboard assim que a instalacao atualiza, com link direto pra rotina - nao precisa mais esperar o erro acontecer de verdade pra descobrir.</td><td>Rotina <strong>"Corrigir outbox_events_entity_type_check"</strong> (a partir de 1.6.20).</td></tr>
                    <tr><td><code>42501: e necessario ser o dono da tabela sale_items</code></td><td>Instalacao que nunca rodou de novo o init SQL do banco local desde que as colunas de unidade (<code>unit_label</code>, <code>unit_external_key</code>, <code>unit_factor</code>) foram adicionadas em <code>pdv.sale_items</code> - persiste mesmo apos atualizar a versao do agente, porque o auto-update nao roda migracao de schema. A partir de 1.6.29 esse erro fica so em log (nao derruba a publicacao de vendas), mas as colunas continuam faltando ate essa rotina rodar.</td><td>Rotina <strong>"Adicionar colunas de unidade em pdv.sale_items"</strong> (a partir de 1.6.29).</td></tr>
                  </table>
                </section>

                <section class="panel">
                  <h2>Credenciais e seguranca</h2>
                  <ul>
                    <li>Bearer token deve vir da variavel de ambiente de maquina <code>PDV_SYNC_ERP_ACCESS_TOKEN</code>.</li>
                    <li>Certificado cliente deve ficar no Windows Certificate Store, referenciado por thumbprint.</li>
                    <li>Fora de <code>localhost</code>, a API ERP deve usar HTTPS.</li>
                    <li>Token, senha de PFX e payload sensivel nao devem ser enviados em prints ou logs de suporte.</li>
                  </ul>
                </section>

                <section class="panel">
                  <h2>Banco local</h2>
                  <p>O banco local e PostgreSQL 17 com pgvector 0.8.0, timezone <code>America/Sao_Paulo</code>.</p>
                  <pre>psql -U ararasuite -d ararasuite -c "SHOW timezone;"
            psql -U ararasuite -d ararasuite -c "SELECT extname, extversion FROM pg_extension WHERE extname = 'vector';"</pre>
                </section>

                <section class="panel">
                  <h2>Atualizacao self-service (botao na bandeja)</h2>
                  <p>O usuario pode atualizar a maquina para a versao mais recente publicada a qualquer momento, sem depender do ERP agendar nada.</p>
                  <table>
                    <tr><th>Etapa</th><th>Descricao</th></tr>
                    <tr><td>1. Bandeja</td><td>Clique com o botao direito no icone da bandeja e escolha <strong>Atualizar App</strong>.</td></tr>
                    <tr><td>2. Escolha</td><td>A janela consulta o ERP e mostra a <strong>versao instalada</strong> e a lista de <strong>versoes permitidas</strong> pelo ERP (nunca uma igual ou anterior a instalada; versoes que exigem um ERP mais novo aparecem desabilitadas com o motivo). Se nao houver nenhuma opcao, informa e nao faz nada; caso contrario, o usuario escolhe qual aplicar.</td></tr>
                    <tr><td>3. Progresso</td><td>Escolhida a versao, uma janela com barra de progresso acompanha download, verificacao de SHA256 e aplicacao em tempo real.</td></tr>
                    <tr><td>4. Aplicacao</td><td><code>self-update.ps1</code> faz backup, substitui binarios e reinicia o servico (mesmo mecanismo do fluxo administrativo, incluindo rollback automatico).</td></tr>
                    <tr><td>5. Retorno</td><td>Ao concluir, a bandeja reabre sozinha e mostra um aviso "Atualizacao concluida".</td></tr>
                  </table>
                  <p style="margin-top:10px;">Se nao houver versao permitida mais nova que a instalada, o agente informa e nao baixa nada. O SyncAgent nunca aplica downgrade, mesmo que alguem force via API local.</p>
                  <p>Endpoints locais usados por esse fluxo:</p>
                  <pre>Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/update-check" -Method Get
            Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/update-now" -Method Post -ContentType "application/json" -Body '{"version":"X.Y.Z"}'
            Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/update-status" -Method Get</pre>
                </section>

                <section class="panel">
                  <h2>Atualizacao administrativa (agendada pelo ERP)</h2>
                  <p>O operador do ERP pode enviar uma atualizacao remota para uma versao especifica, sem acesso direto a esta maquina, em dois modos (contrato Sync 2.14.0): <strong>Aplicar imediatamente</strong> (comportamento historico, o unico que agentes anteriores a esta versao entendem) ou <strong>Confirmar com o usuario</strong> (padrao a partir daqui).</p>
                  <table>
                    <tr><th>Etapa</th><th>Descricao</th></tr>
                    <tr><td>1. Pacote</td><td>O build script registra o pacote automaticamente em <strong>API de Sincronizacao &gt; Pacotes de atualizacao</strong> ao gerar o ZIP.</td></tr>
                    <tr><td>2. ERP Admin</td><td>Em <strong>API de Sincronizacao &gt; Instalacoes do PDV</strong> (ou em <strong>Codigos de Ativacao</strong>, selecionando o codigo da maquina), acao <em>Solicitar atualizacao</em>, escolha o pacote e o modo de aplicacao, e clique <em>Agendar atualizacao</em>.</td></tr>
                    <tr><td>3. Heartbeat</td><td>Em ate 30s, o agente recebe <code>pending_update</code> na resposta do ERP.</td></tr>
                    <tr><td>4. Confirmacao (so no modo "Confirmar com o usuario")</td><td>A bandeja avisa o usuario local com a versao e as notas. Ele pode clicar <strong>Atualizar agora</strong>, escolher <strong>Agendar para...</strong> um horario melhor, ou nao fazer nada - nesse caso a atualizacao aplica sozinha em 5 minutos.</td></tr>
                    <tr><td>5. Download</td><td>O agente baixa o ZIP e verifica o SHA256 antes de prosseguir.</td></tr>
                    <tr><td>6. Atualizacao</td><td><code>self-update.ps1</code> faz backup, substitui binarios e reinicia o servico.</td></tr>
                    <tr><td>7. Rollback</td><td>Se o servico nao iniciar, o script restaura o backup automaticamente.</td></tr>
                  </table>
                  <p style="margin-top:10px;">O PDV App e a bandeja encerram durante a atualizacao (qualquer um dos fluxos desta pagina). O tempo de interrupcao e inferior a 60 segundos. A bandeja reabre sozinha ao final.</p>
                  <p>Endpoints locais do fluxo de confirmacao (usados pela bandeja; tambem chamaveis manualmente para suporte):</p>
                  <pre>Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/pending-update/confirm" -Method Post
            Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/pending-update/schedule" -Method Post -ContentType "application/json" -Body '{"scheduled_at":"2026-09-22T18:00:00Z"}'</pre>
                  <p>Para solicitar verificacao imediata do agendamento administrativo (sem esperar o proximo ciclo, e sem buscar a ultima versao publicada):</p>
                  <pre>Invoke-RestMethod -Uri "http://127.0.0.1:{{options.LocalStatusPort}}/check-update" -Method Post</pre>
                  <p>Ou use o botao <strong>Verificar atualizacao</strong> em Detalhes Tecnicos no PDV App.</p>
                  <p>Log de atualizacao no Windows Event Log:</p>
                  <pre>Get-EventLog -LogName Application -Source "AraraSuite Sync Update" -Newest 20</pre>
                </section>

                <section class="panel">
                  <h2>Atualizacao manual (sem rede ate o ERP)</h2>
                  <p>O mesmo instalador usado para instalar do zero (<code>PdvLocalInstaller-vX.Y.Z.exe</code>) detecta uma instalacao existente e abre em modo <strong>Atualizar</strong>, aplicando o pacote embutido nele mesmo (util para levar por pendrive quando a maquina nao tem acesso ao ERP no momento, ou quando o servico nao esta rodando).</p>
                </section>

                <section class="panel">
                  <h2>Arquivos e servico Windows</h2>
                  <table>
                    <tr><th>Item</th><th>Caminho/valor</th></tr>
                    <tr><td>Servico (Get-Service)</td><td><code>AraraSuiteSync</code></td></tr>
                    <tr><td>Instalacao padrao</td><td><code>C:\Program Files\AraraSuite.com.br</code></td></tr>
                    <tr><td>API local</td><td><code>http://127.0.0.1:{{options.LocalStatusPort}}</code></td></tr>
                    <tr><td>Script de atualizacao</td><td><code>C:\Program Files\AraraSuite.com.br\Sync\Agent\self-update.ps1</code></td></tr>
                    <tr><td>Backup de versoes</td><td><code>C:\Program Files\AraraSuite.com.br\Backups\&lt;versao&gt;\</code></td></tr>
                    <tr><td>Versao instalada</td><td><code>C:\Program Files\AraraSuite.com.br\Sync\Agent\VERSION</code></td></tr>
                    <tr><td>Documentacao tecnica</td><td><code>docs/sync-agent-sprint-1-manual.md</code></td></tr>
                  </table>
                </section>
              </main>
            </body>
            </html>
            """;

        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/html; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private async Task WriteLogsAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var entries = await _localStore.GetRecentTaskLogsAsync(60, cancellationToken);
        var rows = new StringBuilder();

        foreach (var entry in entries)
        {
            var statusClass = entry.Status.Contains("accepted", StringComparison.OrdinalIgnoreCase)
                || entry.Status.Contains("completed", StringComparison.OrdinalIgnoreCase)
                ? "ok"
                : "warn";

            rows.AppendLine($"""
                <tr>
                  <td>{Html(entry.OccurredAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"))}</td>
                  <td>{Html(FormatTaskType(entry.TaskType))}</td>
                  <td>{Html(entry.Title)}</td>
                  <td class="{statusClass}">{Html(entry.Status)}</td>
                  <td>{FormatTaskDetails(entry)}</td>
                </tr>
                """);
        }

        var emptyState = entries.Count == 0
            ? "<p class=\"muted\">Nenhuma tarefa registrada ainda.</p>"
            : string.Empty;

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta http-equiv="refresh" content="15">
              <title>Logs - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                .muted { color: #64748b; margin-top: 0; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 16px; }
                table { width: 100%; border-collapse: collapse; }
                th, td { border-bottom: 1px solid #e2e8f0; padding: 10px; text-align: left; vertical-align: top; }
                th { color: #475569; font-size: 13px; white-space: nowrap; }
                td { font-size: 14px; }
                .ok { color: #047857; font-weight: 600; }
                .warn { color: #b45309; font-weight: 600; }
                .summary { display: flex; gap: 8px; flex-wrap: wrap; margin-bottom: 10px; }
                .pill { background: #e2e8f0; color: #334155; border-radius: 999px; padding: 3px 8px; font-size: 12px; font-weight: 600; }
                .records { margin-top: 8px; max-height: 260px; overflow: auto; border: 1px solid #e2e8f0; border-radius: 8px; }
                .records table { font-size: 12px; }
                .records th, .records td { padding: 6px 8px; }
                pre { margin: 0; max-width: 440px; max-height: 180px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; background: #0f172a; color: #e2e8f0; border-radius: 8px; padding: 10px; font-size: 12px; }
                @media (max-width: 760px) {
                  body { margin: 16px; }
                  table, thead, tbody, th, td, tr { display: block; }
                  thead { display: none; }
                  tr { border-bottom: 1px solid #e2e8f0; padding: 10px 0; }
                  td { border: 0; padding: 6px 0; }
                  pre { max-width: none; }
                  .records table, .records thead, .records tbody, .records th, .records td, .records tr { display: revert; }
                }
              </style>
            </head>
            <body>
              <main>
                <h1>Logs</h1>
                <p class="muted">Ultimas tarefas registradas no banco local. Atualiza automaticamente a cada 15 segundos.</p>
                {{LocalNavHtml(LogsPath)}}
                <section class="panel">
                  {{emptyState}}
                  <table>
                    <thead>
                      <tr><th>Horario</th><th>Tarefa</th><th>Referencia</th><th>Status</th><th>Detalhes</th></tr>
                    </thead>
                    <tbody>
                      {{rows}}
                    </tbody>
                  </table>
                </section>
              </main>
            </body>
            </html>
            """;

        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/html; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private async Task HandleSetupActivationAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var form = await ReadFormAsync(context.Request, cancellationToken);
        var erpApiBaseUrl = form.GetValueOrDefault("erp_api_base_url", string.Empty).Trim();
        var activationCode = form.GetValueOrDefault("activation_code", string.Empty).Trim();

        var result = await _erpActivationClient.ActivateAsync(erpApiBaseUrl, activationCode, cancellationToken);

        // A URL do ERP nao e segredo: guarda em memoria e em disco para as proximas
        // tentativas (inclusive apos reinicio do servico).
        if (!string.IsNullOrWhiteSpace(erpApiBaseUrl))
        {
            lock (_setupHintLock)
            {
                _lastErpApiBaseUrlHint = erpApiBaseUrl;
            }

            PersistErpUrlHint(erpApiBaseUrl);
        }

        var codeIsTerminal = !string.IsNullOrWhiteSpace(result.Code)
            && TerminalActivationErrorCodes.Contains(result.Code);

        lock (_setupHintLock)
        {
            _pendingActivationCodeHint = result.Succeeded || codeIsTerminal ? null : activationCode;
        }

        if (result.Succeeded)
        {
            _manualSyncSignal.TrySignal();
        }

        var echoUrl = result.Succeeded ? null : erpApiBaseUrl;
        var echoCode = result.Succeeded || codeIsTerminal ? null : activationCode;
        await WriteSetupAsync(context.Response, result, echoUrl, echoCode, cancellationToken);
    }

    private async Task HandlePdvSaleReprocessAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var form = await ReadFormAsync(context.Request, cancellationToken);
        var rawSaleId = form.GetValueOrDefault("sale_id", string.Empty);
        if (!Guid.TryParse(rawSaleId, out var saleId))
        {
            await WriteJsonAsync(
                context.Response,
                HttpStatusCode.BadRequest,
                new { error = "invalid_sale_id" },
                cancellationToken);
            return;
        }

        var requeued = await _localStore.RequeueRejectedPdvSaleAsync(saleId, cancellationToken);
        if (requeued)
        {
            _manualSyncSignal.TrySignal();
        }

        await WriteJsonAsync(
            context.Response,
            requeued ? HttpStatusCode.Accepted : HttpStatusCode.NotFound,
            new
            {
                requeued,
                sale_id = saleId,
                message = requeued
                    ? "Venda reenfileirada para reprocessamento."
                    : "Venda rejeitada nao encontrada para reprocessamento."
            },
            cancellationToken);
    }

    private async Task WriteSetupAsync(
        HttpListenerResponse response,
        ActivationResult? activationResult,
        CancellationToken cancellationToken)
        => await WriteSetupAsync(response, activationResult, null, null, cancellationToken);

    private async Task WriteSetupAsync(
        HttpListenerResponse response,
        ActivationResult? activationResult,
        string? submittedErpApiBaseUrl,
        string? submittedActivationCode,
        CancellationToken cancellationToken)
    {
        var effectiveOptions = _effectiveConfigProvider.GetCurrent();
        var messageHtml = activationResult is null
            ? string.Empty
            : BuildActivationMessageHtml(activationResult);

        var estadoAtual = effectiveOptions.NeedsReactivation
            ? "reconexao necessaria"
            : effectiveOptions.IsProvisioned ? "ativado" : "aguardando ativacao";

        var prefillUrl = ResolvePrefillErpUrl(submittedErpApiBaseUrl, effectiveOptions);
        string prefillCode;
        lock (_setupHintLock)
        {
            prefillCode = submittedActivationCode ?? _pendingActivationCodeHint ?? string.Empty;
        }

        var reactivationNoticeHtml = effectiveOptions.IsProvisioned && effectiveOptions.NeedsReactivation
            ? $$"""
                <div class="message warnbox">
                  O ERP nao reconhece mais o token de renovacao desta instalacao e a sincronizacao esta parada
                  desde entao — operadores, produtos e vendas nao sao mais atualizados automaticamente.
                  Peca a um administrador do ERP para gerar um novo codigo em
                  <strong>API de Sincronizacao &gt; Codigos de Ativacao &gt; Gerar codigo de ativacao</strong>
                  e informe-o abaixo para reconectar esta instalacao (instancia anterior: <code>{{Html(effectiveOptions.InstanceId)}}</code>).
                </div>
                """
            : string.Empty;

        var formHtml = effectiveOptions.IsProvisioned && !effectiveOptions.NeedsReactivation
            ? $$"""
                <section class="panel">
                  <h2>Instalacao ativada</h2>
                  <div class="grid">
                    <div><div class="label">Instalacao</div><div class="value">{{Html(effectiveOptions.InstanceId)}}</div></div>
                    <div><div class="label">Tenant ERP</div><div class="value">{{Html(effectiveOptions.TenantId)}}</div></div>
                    <div><div class="label">ERP API</div><div class="value">{{Html(effectiveOptions.ErpApiBaseUrl)}}</div></div>
                    <div><div class="label">Token expira em</div><div class="value">{{Html(effectiveOptions.AccessTokenExpiresAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-")}}</div></div>
                  </div>
                </section>
                """
            : $$"""
                <section class="panel">
                  <h2>{{(effectiveOptions.IsProvisioned ? "Reconectar ao ERP" : "Ativar conexao com o ERP")}}</h2>
                  <form method="post" action="/setup/activate">
                    <label for="erp_api_base_url">URL do ERP</label>
                    <input id="erp_api_base_url" name="erp_api_base_url" type="url" required placeholder="https://erp.exemplo.com" value="{{Html(prefillUrl)}}">
                    <label for="activation_code">Codigo de ativacao</label>
                    <input id="activation_code" name="activation_code" type="text" required autocomplete="off" value="{{Html(prefillCode)}}">
                    <button type="submit">{{(effectiveOptions.IsProvisioned ? "Reconectar" : "Conectar")}}</button>
                  </form>
                  <p class="muted">A URL do ERP fica salva para a proxima vez. O codigo de ativacao e de uso unico e nunca e gravado em disco.</p>
                </section>
                """;

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Ativacao - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                h2 { margin-top: 0; font-size: 20px; }
                .muted { color: #64748b; margin-top: 0; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; }
                .label, label { color: #64748b; font-size: 13px; display: block; margin-bottom: 6px; }
                .value { font-weight: 600; overflow-wrap: anywhere; }
                input { width: 100%; box-sizing: border-box; padding: 10px; border: 1px solid #cbd5e1; border-radius: 6px; margin-bottom: 14px; font-size: 15px; }
                button { padding: 10px 14px; border: 0; border-radius: 6px; background: #2563eb; color: white; cursor: pointer; }
                button:hover { background: #1d4ed8; }
                .message { border-radius: 8px; padding: 12px; margin: 16px 0; font-weight: 600; }
                .okbox { background: #dcfce7; color: #166534; }
                .warnbox { background: #fef3c7; color: #92400e; }
                code { background: #e2e8f0; border-radius: 4px; padding: 2px 5px; }
              </style>
            </head>
            <body>
              <main>
                <h1>Ativacao do Sync Agent</h1>
                <p class="muted">Conecte esta instalacao ao ERP usando um codigo de ativacao.</p>
                <p class="muted">Estado atual: <strong>{{Html(estadoAtual)}}</strong></p>
                {{LocalNavHtml(SetupPath)}}
                {{messageHtml}}
                {{reactivationNoticeHtml}}
                {{formHtml}}
                <section class="panel">
                  <h2>Regra de seguranca</h2>
                  <p>O SyncAgent nao armazena usuario e senha do ERP. O codigo de ativacao e usado uma unica vez para emitir credenciais tecnicas desta maquina.</p>
                  <p>Enquanto a instalacao estiver <code>not_provisioned</code> ou precisar de reconexao, a sincronizacao permanece bloqueada.</p>
                </section>
              </main>
            </body>
            </html>
            """;

        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)(activationResult?.Succeeded == false ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        response.ContentType = "text/html; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private string ResolvePrefillErpUrl(string? submitted, EffectiveSyncAgentConfiguration effectiveOptions)
    {
        if (!string.IsNullOrWhiteSpace(submitted))
        {
            return submitted.Trim();
        }

        lock (_setupHintLock)
        {
            if (!string.IsNullOrWhiteSpace(_lastErpApiBaseUrlHint))
            {
                return _lastErpApiBaseUrlHint!;
            }
        }

        var fromDisk = ReadErpUrlHintFromDisk();
        if (!string.IsNullOrWhiteSpace(fromDisk))
        {
            return fromDisk!;
        }

        if (effectiveOptions.IsProvisioned && !string.IsNullOrWhiteSpace(effectiveOptions.ErpApiBaseUrl))
        {
            return effectiveOptions.ErpApiBaseUrl;
        }

        var configured = _options.CurrentValue.ErpApiBaseUrl;
        if (!string.IsNullOrWhiteSpace(configured) && !IsPlaceholderErpUrl(configured))
        {
            return configured;
        }

        return string.Empty;
    }

    private static bool IsPlaceholderErpUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        foreach (var placeholder in PlaceholderErpUrls)
        {
            if (string.Equals(placeholder, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private string? ResolveSetupHintFilePath()
    {
        var configured = _provisioningOptions.CurrentValue.SetupHintFile;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var protectedFile = _provisioningOptions.CurrentValue.ProtectedFile;
        if (string.IsNullOrWhiteSpace(protectedFile))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(protectedFile));
        return string.IsNullOrWhiteSpace(directory)
            ? "setup-hint.json"
            : Path.Combine(directory, "setup-hint.json");
    }

    private string? ReadErpUrlHintFromDisk()
    {
        try
        {
            var path = ResolveSetupHintFilePath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var node = JsonNode.Parse(File.ReadAllText(path));
            var url = node?["erpApiBaseUrl"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(url) ? null : url;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao ler o hint da URL do ERP para a tela de ativacao.");
            return null;
        }
    }

    private void PersistErpUrlHint(string erpApiBaseUrl)
    {
        try
        {
            var path = ResolveSetupHintFilePath();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(new { erpApiBaseUrl = erpApiBaseUrl.Trim() }, JsonOptions);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao gravar o hint da URL do ERP para a tela de ativacao.");
        }
    }

    private static string BuildActivationMessageHtml(ActivationResult result)
    {
        if (result.Succeeded)
        {
            return "<div class=\"message okbox\">&#9989; Ativacao aceita pelo ERP. Sincronizacao iniciada."
                + $"<br><span style=\"font-weight:400\">{Html(result.Message)}</span></div>";
        }

        var codePrefix = string.IsNullOrWhiteSpace(result.Code)
            ? string.Empty
            : $"<code>{Html(result.Code)}</code> &mdash; ";
        var hint = ActivationErrorHint(result.Code);
        var hintHtml = string.IsNullOrEmpty(hint)
            ? string.Empty
            : $"<br><span style=\"font-weight:400\">{Html(hint)}</span>";
        return $"<div class=\"message warnbox\">{codePrefix}{Html(result.Message)}{hintHtml}</div>";
    }

    private static string ActivationErrorHint(string? code)
    {
        if (code is null)
        {
            return string.Empty;
        }

        return code switch
        {
            "activation_code_used" => "Esse codigo ja foi consumido. Gere um novo em API de Sincronizacao > Codigos de Ativacao no ERP e, se sobrar uma instalacao orfa, remova-a antes.",
            "activation_code_expired" => "O codigo expirou. Gere um novo no ERP e use em seguida.",
            "activation_code_revoked" => "O codigo foi revogado. Gere um novo no ERP.",
            "activation_code_not_found" => "Codigo nao encontrado neste ERP. Confira se copiou o codigo inteiro e se a URL do ERP e a do cliente certo.",
            "already_provisioned" => "Esta instalacao ja esta ativada. Reconexao exige acao administrativa de reprovisionamento.",
            "invalid_erp_url" => "Confira o endereco do ERP (fora de localhost precisa comecar com https://).",
            "erp_unreachable" => "O agente nao alcancou o ERP. Verifique rede, firewall e se a URL esta correta.",
            "activation_timeout" => "O ERP demorou para responder. Verifique a conexao e tente de novo.",
            "invalid_response" => "O ERP respondeu em formato inesperado. Confira a versao do ERP.",
            "tenant_invalid" => "O ERP nao tem o ID do cliente do CP configurado. Ajuste em Configuracoes > Plano / Aplicar Configuracoes no CP.",
            _ when code.StartsWith("http_", StringComparison.OrdinalIgnoreCase)
                => "URL do ERP correta? Pode faltar a rota /v1/sync neste dominio.",
            _ => string.Empty,
        };
    }

    private async Task WriteHtmlAsync(HttpListenerResponse response, string html, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/html; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private static string? ReadQueryParam(string? queryString, string name)
    {
        if (string.IsNullOrEmpty(queryString))
        {
            return null;
        }

        foreach (var part in queryString.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (WebUtility.UrlDecode(kv[0]) == name)
            {
                return kv.Length > 1 ? WebUtility.UrlDecode(kv[1]) : string.Empty;
            }
        }

        return null;
    }

    private async Task WriteConfigIndexAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var arpaEnabled = _arpaSettingsStore.IsEffectivelyEnabled();
        var arpaCount = _arpaConnectionsStore.ReadAll().Count;
        var arpaLine = arpaEnabled
            ? $"{arpaCount} conexao(oes) configurada(s)."
            : "Coletor desligado.";

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Configuracoes - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                h2 { margin: 0 0 6px; font-size: 18px; }
                .muted { color: #64748b; margin: 0; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                a.cardlink { display: block; text-decoration: none; color: inherit; }
                a.cardlink:hover .panel { border-color: #93c5fd; }
              </style>
            </head>
            <body>
              <main>
                <h1>Configuracoes</h1>
                <p class="muted">Configuracao local deste agente.</p>
                {{LocalNavHtml(ConfigPath)}}
                <a class="cardlink" href="/config/arpa">
                  <section class="panel">
                    <h2>Arpa Control</h2>
                    <p class="muted">Conexoes com bancos Arpa Control para importar produtos, clientes e estoque. {{Html(arpaLine)}}</p>
                  </section>
                </a>
                <a class="cardlink" href="/dead-letter">
                  <section class="panel">
                    <h2>Dead-letter</h2>
                    <p class="muted">Eventos recusados pelo ERP: motivo por tipo e encerramento dos ja superados por um envio posterior aceito.</p>
                  </section>
                </a>
                <a class="cardlink" href="/config/local-db">
                  <section class="panel">
                    <h2>Manutencao do banco local</h2>
                    <p class="muted">Rodar SQL de reparo no banco Postgres local deste agente, com credencial admin informada na hora.</p>
                  </section>
                </a>
              </main>
            </body>
            </html>
            """;

        await WriteHtmlAsync(response, html, cancellationToken);
    }

    /// <summary>
    /// Pagina de manutencao do banco local (Configuracoes &gt; Manutencao do
    /// banco local). Roda SQL livre no Postgres local do agente (nao no Arpa)
    /// com uma credencial admin informada na hora - nunca gravada. Existe
    /// porque o runtime conecta com um usuario so-DML de proposito (sem
    /// ALTER TABLE), entao reparos de schema (ex.: uma CHECK constraint presa
    /// numa lista antiga apos o contrato Sync ganhar um entity_type novo)
    /// exigem essa via administrativa explicita.
    /// </summary>
    private async Task WriteConfigLocalDbAsync(
        HttpListenerResponse response,
        string? flashMessage,
        string? queryString,
        CancellationToken cancellationToken)
    {
        var messageHtml = string.IsNullOrWhiteSpace(flashMessage)
            ? string.Empty
            : $"""<div class="message okbox">{Html(flashMessage)}</div>""";

        // Pre-seleciona a rotina quando chega por um link direto (ex.: alerta
        // de outbox_events_entity_type_check desatualizada no dashboard) -
        // poupa o usuario de precisar achar a rotina certa no dropdown.
        var preselectedRoutine = ReadQueryParam(queryString, "routine");

        var preselectedDescription = "";
        var routineOptions = new StringBuilder();
        routineOptions.Append("""<option value="">Selecione...</option>""");
        foreach (var routine in LocalDbMaintenanceRunner.Routines)
        {
            var selectedAttr = routine.Key == preselectedRoutine ? " selected" : "";
            if (routine.Key == preselectedRoutine)
            {
                preselectedDescription = routine.Description;
            }
            routineOptions.Append(
                $"""<option value="{Html(routine.Key)}" data-desc="{Html(routine.Description)}"{selectedAttr}>{Html(routine.Label)}</option>""");
        }

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Manutencao do banco local - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                h2 { margin-top: 0; font-size: 18px; }
                .muted { color: #64748b; margin-top: 0; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                label { color: #64748b; font-size: 13px; display: block; margin-bottom: 6px; }
                input, textarea, select { width: 100%; box-sizing: border-box; padding: 10px; border: 1px solid #cbd5e1; border-radius: 6px; margin-bottom: 14px; font-size: 14px; font-family: inherit; background: white; }
                textarea { font-family: Consolas, monospace; min-height: 160px; resize: vertical; }
                button { padding: 10px 14px; border: 0; border-radius: 6px; background: #b45309; color: white; cursor: pointer; }
                button:hover { background: #92400e; }
                button:disabled { background: #cbd5e1; cursor: not-allowed; }
                button.secondary { background: #64748b; }
                button.secondary:hover { background: #475569; }
                .message { border-radius: 8px; padding: 12px; margin: 16px 0; font-weight: 600; }
                .okbox { background: #dcfce7; color: #166534; }
                .warnbox { background: #fef3c7; color: #92400e; }
                #routine-desc { font-size: 13px; color: #475569; margin: -6px 0 14px; min-height: 1.2em; }
                #status, #status-routine { margin-top: 10px; font-weight: 600; white-space: pre-wrap; }
                hr { border: 0; border-top: 1px solid #e2e8f0; margin: 20px 0; }
              </style>
            </head>
            <body>
              <main>
                <h1>Manutencao do banco local</h1>
                <p class="muted">Roda SQL diretamente no Postgres local deste agente (nao no Arpa) - schemas <code>sync_agent</code> e <code>pdv</code>.</p>
                {{LocalNavHtml(ConfigPath)}}
                {{messageHtml}}
                <section class="panel">
                  <div class="message warnbox">
                    Executa direto no banco, sem desfazer automatico. A credencial e usada uma vez
                    e nunca e gravada.
                  </div>
                  <label for="f_admin_user">Usuario admin do Postgres local</label>
                  <input id="f_admin_user" name="admin_user" type="text" autocomplete="off" placeholder="postgres" value="postgres">
                  <label for="f_admin_password">Senha</label>
                  <input id="f_admin_password" name="admin_password" type="password" autocomplete="off">
                  <button type="button" class="secondary" onclick="testConnection()">Testar conexao</button>
                  <div id="status-test"></div>

                  <hr>

                  <h2>Rotina conhecida</h2>
                  <p class="muted" style="margin-bottom:10px">Reparos ja catalogados - reaparecem em varias instalacoes (ex.: base criada antes de um contrato Sync novo). Sem copiar/colar SQL.</p>
                  <label for="f_routine">Rotina</label>
                  <select id="f_routine" onchange="document.getElementById('routine-desc').textContent = this.selectedOptions[0].dataset.desc || '';">
                    {{routineOptions}}
                  </select>
                  <div id="routine-desc">{{Html(preselectedDescription)}}</div>
                  <button type="button" id="btn-routine" onclick="runRoutine()">Executar rotina selecionada</button>
                  <div id="status-routine"></div>

                  <hr>

                  <h2>SQL livre</h2>
                  <p class="muted" style="margin-bottom:10px">Para reparos ainda nao catalogados como rotina.</p>
                  <label for="f_sql">SQL</label>
                  <textarea id="f_sql" spellcheck="false" placeholder="ALTER TABLE sync_agent.outbox_events ..."></textarea>
                  <button type="button" onclick="if(confirm('Executar esse SQL no banco local agora?'))runSql()">Executar SQL</button>
                  <div id="status"></div>
                </section>
              </main>
              <script>
                function creds(){
                  return { admin_user: document.getElementById('f_admin_user').value, admin_password: document.getElementById('f_admin_password').value };
                }
                function clearPassword(){ document.getElementById('f_admin_password').value = ''; }
                function testConnection(){
                  var status = document.getElementById('status-test');
                  status.style.color = '#1f2937';
                  status.textContent = 'Testando...';
                  fetch('/config/local-db/test', { method: 'POST', body: new URLSearchParams(creds()) })
                    .then(function(r){ return r.json(); })
                    .then(function(j){
                      status.style.color = j.ok ? '#166534' : '#92400e';
                      status.textContent = j.message || (j.ok ? 'OK.' : 'Falha.');
                    })
                    .catch(function(e){ status.style.color = '#92400e'; status.textContent = String(e); });
                }
                function runRoutine(){
                  var key = document.getElementById('f_routine').value;
                  if(!key){ alert('Selecione uma rotina.'); return; }
                  var label = document.getElementById('f_routine').selectedOptions[0].text;
                  if(!confirm('Executar a rotina "' + label + '" no banco local agora?')) return;
                  var status = document.getElementById('status-routine');
                  status.style.color = '#1f2937';
                  status.textContent = 'Executando...';
                  var body = new URLSearchParams(creds()); body.set('key', key);
                  fetch('/config/local-db/routine', { method: 'POST', body: body })
                    .then(function(r){ return r.json(); })
                    .then(function(j){
                      status.style.color = j.ok ? '#166534' : '#92400e';
                      status.textContent = j.message || (j.ok ? 'OK.' : 'Falha.');
                      if(j.ok){ clearPassword(); }
                    })
                    .catch(function(e){ status.style.color = '#92400e'; status.textContent = String(e); });
                }
                function runSql(){
                  var status = document.getElementById('status');
                  status.style.color = '#1f2937';
                  status.textContent = 'Executando...';
                  var body = new URLSearchParams(creds()); body.set('sql', document.getElementById('f_sql').value);
                  fetch('/config/local-db', { method: 'POST', body: body })
                    .then(function(r){ return r.json(); })
                    .then(function(j){
                      status.style.color = j.ok ? '#166534' : '#92400e';
                      status.textContent = j.message || (j.ok ? 'OK.' : 'Falha.');
                      if(j.ok){ clearPassword(); }
                    })
                    .catch(function(e){ status.style.color = '#92400e'; status.textContent = String(e); });
                }
              </script>
            </body>
            </html>
            """;

        await WriteHtmlAsync(response, html, cancellationToken);
    }

    private async Task HandleConfigLocalDbExecuteAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var form = await ReadFormAsync(context.Request, MaxConfigFormBytes, cancellationToken);
        var adminUser = form.GetValueOrDefault("admin_user", string.Empty).Trim();
        var adminPassword = form.GetValueOrDefault("admin_password", string.Empty);
        var sql = form.GetValueOrDefault("sql", string.Empty);

        var result = await _localDbMaintenanceRunner.ExecuteAsync(adminUser, adminPassword, sql, cancellationToken);
        await WriteJsonAsync(
            context.Response,
            HttpStatusCode.OK,
            new { ok = result.Ok, message = result.Message },
            cancellationToken);
    }

    private async Task HandleConfigLocalDbTestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var form = await ReadFormAsync(context.Request, MaxConfigFormBytes, cancellationToken);
        var adminUser = form.GetValueOrDefault("admin_user", string.Empty).Trim();
        var adminPassword = form.GetValueOrDefault("admin_password", string.Empty);

        var result = await _localDbMaintenanceRunner.TestConnectionAsync(adminUser, adminPassword, cancellationToken);
        await WriteJsonAsync(
            context.Response,
            HttpStatusCode.OK,
            new { ok = result.Ok, message = result.Message },
            cancellationToken);
    }

    private async Task HandleConfigLocalDbRoutineAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var form = await ReadFormAsync(context.Request, MaxConfigFormBytes, cancellationToken);
        var adminUser = form.GetValueOrDefault("admin_user", string.Empty).Trim();
        var adminPassword = form.GetValueOrDefault("admin_password", string.Empty);
        var routineKey = form.GetValueOrDefault("key", string.Empty).Trim();

        var result = await _localDbMaintenanceRunner.ExecuteRoutineAsync(routineKey, adminUser, adminPassword, cancellationToken);
        await WriteJsonAsync(
            context.Response,
            HttpStatusCode.OK,
            new { ok = result.Ok, message = result.Message },
            cancellationToken);
    }

    private async Task WriteConfigArpaAsync(
        HttpListenerResponse response,
        string? queryString,
        string? flashMessage,
        CancellationToken cancellationToken)
    {
        var enabled = _arpaSettingsStore.IsEffectivelyEnabled();
        var erpBatchSize = _erpDispatcherSettingsStore.EffectiveBatchSize();
        var syncNowEntityChecksHtml = BuildEntityTypeChecksHtml("sync_now_entities", "sne");
        var connections = _arpaConnectionsStore.ReadAll();
        var lojasEmUsoJson = JsonSerializer.Serialize(
            connections
                .Where(c => !string.IsNullOrWhiteSpace(c.LojaCodigo))
                .Select(c => new { id = c.Id, nome = c.Nome, lojaCodigo = c.LojaCodigo }),
            JsonOptions);

        var msg = flashMessage ?? ReadQueryParam(queryString, "msg");

        var blocks = _arpaConnectionBlocks.Snapshot;
        var depWarnings = _arpaConnectionBlocks.WarningsSnapshot;
        // "Informar!" na coluna Tabela so para o bloqueio de tabela de preco; dependencia
        // pendente (views/banco local) ganha selo proprio na linha da conexao.
        var blockedIds = blocks.Where(b => b.Kinds.HasFlag(ArpaBlockKind.TabelaPreco))
            .Select(b => b.ConnectionId).ToHashSet(StringComparer.Ordinal);
        var depBlocks = blocks.Where(b => b.Kinds.HasFlag(ArpaBlockKind.Dependencias))
            .ToDictionary(b => b.ConnectionId, b => b.Reason, StringComparer.Ordinal);
        var depWarns = depWarnings.ToDictionary(b => b.ConnectionId, b => b.Reason, StringComparer.Ordinal);
        var blocksHtml = string.Concat(blocks.Select(b =>
            b.Kinds.HasFlag(ArpaBlockKind.Dependencias)
                ? $"""<div class="message warnbox">&#9888; PAUSADA - {ArpaDependencyHtml.LinkPrepararViews(Html(b.Reason), b.ConnectionId)} <button type="button" class="mini" onclick="editConn('{Html(b.ConnectionId)}')">Resolver agora</button></div>"""
                : $"""<div class="message warnbox">{Html(b.Reason)} <button type="button" class="mini" onclick="editConn('{Html(b.ConnectionId)}')">Escolher agora</button></div>"""))
            + string.Concat(depWarnings.Select(b => $"""<div class="message infobox">{ArpaDependencyHtml.LinkPrepararViews(Html(b.Reason), b.ConnectionId)}</div>"""));
        var depsMap = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var kv in depWarns)
        {
            depsMap[kv.Key] = new { reason = kv.Value, pausa = false, dba = false };
        }

        foreach (var kv in depBlocks)
        {
            depsMap[kv.Key] = new { reason = kv.Value, pausa = true, dba = ArpaDependencyHtml.PrecisaPrepararViews(kv.Value) };
        }

        var depsJson = JsonSerializer.Serialize(depsMap, JsonOptions);

        var todayIso = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = new StringBuilder();
        if (connections.Count == 0)
        {
            rows.Append("<tr><td colspan=\"7\" class=\"muted\">Nenhuma conexao. Use o formulario abaixo para adicionar.</td></tr>");
        }

        foreach (var c in connections)
        {
            var toggles = string.Join(" ", new[]
            {
                c.SyncProdutos ? "Produtos" : null,
                c.SyncClientes ? "Clientes" : null,
                c.SyncEstoque ? "Estoque" : null,
                c.SyncVendas ? "Vendas" : null,
                c.SyncFinanceiro ? "Financeiro" : null,
                c.SyncCompra ? "Compras" : null,
                c.SyncCobranca ? "Cobranca" : null,
                c.SyncPlanoHistorico ? "Plano-hist" : null,
                c.SyncOrdemServico ? "OS" : null,
            }.Where(t => t is not null));

            rows.Append($$"""
                <tr>
                  <td>{{Html(c.Nome)}}{{(c.Enabled ? "" : " <span class=\"muted\">(inativa)</span>")}}{{ArpaDependencyHtml.Badge(c.Id, depBlocks, depWarns)}}</td>
                  <td>{{Html($"{c.Host}:{c.Port}/{c.Database}")}}</td>
                  <td>{{Html(string.IsNullOrWhiteSpace(c.LojaCodigo) ? "-" : c.LojaCodigo)}}</td>
                  <td>{{(blockedIds.Contains(c.Id) ? "<span class=\"warn\">Informar!</span>" : Html(string.IsNullOrWhiteSpace(c.TabelaPreco) ? "Automatica" : c.TabelaPreco))}}</td>
                  <td>{{Html(toggles)}}</td>
                  <td>{{Html(c.Username)}}</td>
                  <td style="white-space:nowrap">
                    <button type="button" class="mini" onclick="editConn('{{Html(c.Id)}}')">Editar</button>
                    <button type="button" class="mini" onclick="startSync()">Sincronizar</button>
                    <select id="resync_scope_{{Html(c.Id)}}" class="mini" style="width:auto; display:inline-block" onchange="onResyncScopeChange('{{Html(c.Id)}}')">
                      <option value="all">Tudo</option>
                      <option value="3m">Ultimos 3 meses</option>
                      <option value="1d">Ontem e hoje</option>
                      <option value="custom">Data especifica...</option>
                    </select>
                    <span id="resync_range_{{Html(c.Id)}}" style="display:none">
                      de <input type="date" id="resync_date_{{Html(c.Id)}}" class="mini" style="width:auto; display:inline-block" max="{{todayIso}}">
                      ate <input type="date" id="resync_until_{{Html(c.Id)}}" class="mini" style="width:auto; display:inline-block" max="{{todayIso}}">
                    </span>
                    <button type="button" class="mini" id="resync_btn_{{Html(c.Id)}}" onclick="fullResync('{{Html(c.Id)}}')">Sincronizar tudo</button>
                    <button type="button" class="mini danger" id="resync_cancel_{{Html(c.Id)}}" style="display:none" onclick="cancelResync('{{Html(c.Id)}}')">Cancelar reenvio</button>
                    <button type="button" class="mini danger" onclick="if(confirm('Remover a conexao {{Html(c.Nome)}}?'))postAct('delete','{{Html(c.Id)}}')">Remover</button>
                    <div id="resync_state_{{Html(c.Id)}}" class="warn" style="margin-top:6px; white-space:normal; display:none"></div>
                    <div style="margin-top:6px">
                      {{BuildEntityTypeChecksHtml($"resync_entities_{Html(c.Id)}", $"re_{Html(c.Id)}", compact: true)}}
                    </div>
                  </td>
                </tr>
                """);
        }

        // Senha NAO vai para o navegador; ao editar, o campo fica vazio e o save
        // mantem a senha atual quando enviado em branco.
        var connectionsJson = JsonSerializer.Serialize(
            connections.ToDictionary(
                c => c.Id,
                c => new
                {
                    id = c.Id,
                    nome = c.Nome,
                    host = c.Host,
                    port = c.Port,
                    database = c.Database,
                    username = c.Username,
                    lojaCodigo = c.LojaCodigo,
                    tabelaPreco = c.TabelaPreco,
                    empresaCnpj = c.EmpresaCnpj,
                    empresaNome = c.EmpresaNome,
                    controlaEstoque = c.ControlaEstoque,
                    syncProdutos = c.SyncProdutos,
                    syncClientes = c.SyncClientes,
                    syncEstoque = c.SyncEstoque,
                    syncVendas = c.SyncVendas,
                    syncFinanceiro = c.SyncFinanceiro,
                    syncCompra = c.SyncCompra,
                    syncCobranca = c.SyncCobranca,
                    syncPlanoHistorico = c.SyncPlanoHistorico,
                    syncOrdemServico = c.SyncOrdemServico,
                    batchSize = c.BatchSize,
                    enabled = c.Enabled,
                    // so o estado; usuario/senha das views nunca vao para o navegador
                    viewsAuto = c.ViewsAutoLigada,
                }),
            JsonOptions);
        var msgHtml = string.IsNullOrWhiteSpace(msg)
            ? string.Empty
            : $"""<div class="message okbox">{Html(msg!)}</div>""";
        var toggleStatusClass = enabled ? "ok" : "warn";
        var toggleStatusLabel = enabled ? "Ativado" : "Desativado";
        var toggleHint = enabled
            ? "As conexoes ativas abaixo estao coletando."
            : "Nenhuma conexao coleta enquanto o coletor estiver desativado.";
        var toggleButtonClass = enabled ? "danger" : string.Empty;
        var toggleButtonLabel = enabled ? "Desativar coletor" : "Ativar coletor";
        var toggleConfirmJs = enabled
            ? "confirm('Desativar o coletor Arpa? As conexoes abaixo param de coletar ate serem reativadas aqui.')"
            : "true";

        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Configuracoes - Arpa - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 26px; }
                h2 { font-size: 18px; }
                .muted { color: #64748b; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                table { width: 100%; border-collapse: collapse; }
                th, td { border-bottom: 1px solid #e2e8f0; padding: 8px; text-align: left; font-size: 14px; vertical-align: top; }
                th { color: #475569; font-size: 13px; }
                label { display: block; color: #64748b; font-size: 13px; margin: 10px 0 4px; }
                input[type=text], input[type=password], input[type=number] { width: 100%; box-sizing: border-box; padding: 8px; border: 1px solid #cbd5e1; border-radius: 6px; font-size: 14px; }
                .row2 { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
                .row3 { display: grid; grid-template-columns: 2fr 1fr 1fr; gap: 12px; }
                .checks { display: flex; gap: 16px; margin-top: 10px; flex-wrap: wrap; align-items: center; }
                .checks label { display: inline-flex; align-items: center; gap: 6px; margin: 0; color: #1f2937; }
                button { padding: 9px 13px; border: 0; border-radius: 6px; background: #2563eb; color: white; cursor: pointer; font-size: 14px; }
                button:hover { background: #1d4ed8; }
                button.secondary { background: #64748b; }
                button.mini { padding: 5px 8px; font-size: 12px; background: #eef2ff; color: #3730a3; vertical-align: middle; }
                button.mini.danger { background: #fee2e2; color: #991b1b; }
                select.mini, input.mini { padding: 4px 6px; font-size: 12px; border: 1px solid #cbd5e1; border-radius: 6px; background: white; color: #1f2937; vertical-align: middle; }
                button.danger { background: #dc2626; }
                .message { border-radius: 8px; padding: 12px; margin: 14px 0; font-weight: 600; }
                .okbox { background: #dcfce7; color: #166534; }
                .warnbox { background: #fef3c7; color: #92400e; }
                .ok { color: #047857; }
                .warn { color: #b45309; }
                .togglebar { display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
                #status { margin-top: 10px; font-weight: 600; white-space: pre-wrap; }
                details { margin-top: 14px; border-top: 1px solid #e2e8f0; padding-top: 10px; }
                summary { cursor: pointer; font-weight: 600; color: #334155; }
                details.dba { border: 1px solid #f59e0b; border-radius: 8px; padding: 10px 14px; background: #fffbeb; }
                details.dba > summary { color: #92400e; font-size: 15px; }
                details.dba[open] > summary { margin-bottom: 8px; }
                .infobox { background: #e0f2fe; color: #075985; }
                .depbadge { display: inline-block; margin-left: 6px; padding: 2px 8px; border-radius: 999px; font-size: 12px; font-weight: 600; }
                .depbadge.pausa { background: #fef3c7; color: #92400e; }
                .depbadge.aviso { background: #e2e8f0; color: #475569; }
                button:disabled { opacity: .7; cursor: not-allowed; }
                button.busy { cursor: progress; }
                .spinner { display: inline-block; width: 12px; height: 12px; margin-right: 8px; vertical-align: -2px; border: 2px solid rgba(255, 255, 255, .45); border-top-color: #ffffff; border-radius: 50%; animation: btnspin .8s linear infinite; }
                @keyframes btnspin { to { transform: rotate(360deg); } }
                @media (prefers-reduced-motion: reduce) { .spinner { animation-duration: 2.4s; } }
                select { width: 100%; box-sizing: border-box; padding: 8px; border: 1px solid #cbd5e1; border-radius: 6px; font-size: 14px; background: white; }
                #synclog { background: #0f172a; color: #e2e8f0; border-radius: 8px; padding: 14px; margin: 10px 0 0; max-height: 340px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; font-size: 13px; line-height: 1.5; }
                #synclog .warn { color: #fbbf24; }
                .syncsteps { display: flex; gap: 8px; flex-wrap: wrap; margin: 12px 0 0; }
                .syncstep { display: flex; align-items: center; gap: 6px; padding: 6px 10px; border-radius: 999px; background: #e2e8f0; color: #64748b; font-size: 12px; font-weight: 600; }
                .syncstep .dot { width: 8px; height: 8px; border-radius: 50%; background: #94a3b8; flex: none; }
                .syncstep.active { background: #dbeafe; color: #1d4ed8; }
                .syncstep.active .dot { background: #2563eb; box-shadow: 0 0 0 3px rgba(37, 99, 235, .25); }
                .syncstep.done { background: #dcfce7; color: #166534; }
                .syncstep.done .dot { background: #16a34a; }
                .syncstep.warn { background: #fef3c7; color: #92400e; }
                .syncstep.warn .dot { background: #d97706; }
                .syncdrain { margin-top: 12px; }
                .drainbar { height: 10px; border-radius: 999px; background: #e2e8f0; overflow: hidden; }
                .drainbarfill { height: 100%; width: 0%; background: #2563eb; transition: width .4s ease; }
                .drainbarfill.warn { background: #d97706; }
                .drainbarfill.indeterminate { width: 30% !important; transition: none; animation: drainslide 1.2s ease-in-out infinite; }
                @keyframes drainslide { from { transform: translateX(-100%); } to { transform: translateX(340%); } }
              </style>
            </head>
            <body>
              <main>
                <h1>Configuracoes &rsaquo; Arpa</h1>
                <p class="muted">Cada conexao aponta para um banco Arpa Control e e mapeada a uma Loja/Estoque do ERP. As conexoes ficam salvas nesta maquina (cifradas por DPAPI).</p>
                {{LocalNavHtml(ConfigPath)}}
                {{msgHtml}}
                {{blocksHtml}}

                <section class="panel togglebar">
                  <div>
                    <h2 style="margin:0">Coletor Arpa: <span class="{{toggleStatusClass}}">{{toggleStatusLabel}}</span></h2>
                    <p class="muted" style="margin:4px 0 0">{{toggleHint}}</p>
                  </div>
                  <button type="button" class="{{toggleButtonClass}}" onclick="if({{toggleConfirmJs}})toggleEnabled()">{{toggleButtonLabel}}</button>
                </section>

                <section class="panel">
                  <h2>Envio ao ERP</h2>
                  <p class="muted" style="margin:4px 0 0">Quantos eventos ja coletados vao em cada envio ao ERP (POST /v1/sync/events:batch). Nao confundir com o Batch size de cada conexao Arpa abaixo, que e sobre leitura, nao envio.</p>
                  <label for="erp_batch_size">Tamanho do lote de envio</label>
                  <input type="number" id="erp_batch_size" min="1" max="5000" value="{{erpBatchSize}}" style="max-width:160px">
                  <button type="button" class="mini" onclick="saveErpBatchSize()">Salvar</button>
                  <span id="erp_batch_status" class="muted"></span>
                </section>

                <section class="panel">
                  <h2>Sincronizar agora</h2>
                  <p class="muted" style="margin:4px 0 0">Escolha o que sincronizar ao clicar em "Sincronizar" em qualquer conexao abaixo. Vale so para o proximo ciclo — nao muda o que fica ligado permanentemente por conexao.</p>
                  {{syncNowEntityChecksHtml}}
                </section>

                <section class="panel">
                  <h2>Conexoes</h2>
                  <div style="overflow-x: auto">
                    <table>
                      <tr><th>Nome</th><th>Banco</th><th>Loja</th><th>Tabela de preco</th><th>Sincroniza</th><th>Usuario</th><th></th></tr>
                      {{rows}}
                    </table>
                  </div>
                </section>

                <section class="panel" id="synclogpanel" hidden>
                  <div style="display:flex; align-items:center; justify-content:space-between; gap:10px; flex-wrap:wrap">
                    <h2 style="margin:0">Sincronizacao</h2>
                    <button type="button" id="synclogclose" class="secondary" onclick="closeSyncLog()" hidden>Fechar</button>
                  </div>
                  <div id="syncsteps" class="syncsteps"></div>
                  <div id="syncdrain" class="syncdrain" hidden>
                    <div class="drainbar"><div id="syncdrainfill" class="drainbarfill"></div></div>
                    <div id="syncdraintext" class="muted" style="margin-top:6px"></div>
                  </div>
                  <pre id="synclog">Iniciando...</pre>
                </section>

                <section class="panel">
                  <h2 id="formtitle">Adicionar conexao</h2>
                  <form id="connform">
                    <input type="hidden" name="id" id="f_id">
                    <div class="row2">
                      <div><label for="f_nome">Nome</label><input type="text" id="f_nome" name="nome" required placeholder="Ex.: Loja Centro"></div>
                      <div>
                        <label for="f_empresa_select">Empresa (ERP)</label>
                        <select id="f_empresa_select" onchange="onEmpresaChange()"></select>
                        <input type="hidden" id="f_empresa_cnpj" name="empresa_cnpj">
                        <input type="hidden" id="f_empresa_nome" name="empresa_nome">
                      </div>
                    </div>
                    <div class="row2">
                      <div>
                        <label for="f_loja_select">Loja/Estoque (ERP)</label>
                        <select id="f_loja_select" onchange="onLojaSelectChange()"></select>
                        <input type="hidden" id="f_loja" name="loja_codigo">
                        <div id="loja_warning" class="muted" style="margin-top:4px; font-size:12px"></div>
                      </div>
                      <div id="tabela_row" style="display:none">
                        <label for="f_tabela">Tabela de preco (ERP)</label>
                        <select id="f_tabela" name="tabela_preco"></select>
                        <div id="tabela_hint" class="muted" style="margin-top:4px; font-size:12px"></div>
                      </div>
                    </div>
                    <div class="row3">
                      <div><label for="f_host">Host</label><input type="text" id="f_host" name="host" required placeholder="127.0.0.1"></div>
                      <div><label for="f_port">Porta</label><input type="number" id="f_port" name="port" value="5432" min="1" max="65535"></div>
                      <div><label for="f_db">Database</label><input type="text" id="f_db" name="database" required placeholder="control"></div>
                    </div>
                    <div class="row3">
                      <div><label for="f_user">Usuario (read-only)</label><input type="text" id="f_user" name="username" required placeholder="ararasuite_sync_ro"></div>
                      <div><label for="f_pass">Senha</label><input type="password" id="f_pass" name="password" autocomplete="off"></div>
                      <div><label for="f_batch">Batch size</label><input type="number" id="f_batch" name="batch_size" value="5000" min="1" max="50000"></div>
                    </div>
                    <div class="checks">
                      <label><input type="checkbox" id="f_produtos" name="sync_produtos" checked> Produtos</label>
                      <label><input type="checkbox" id="f_clientes" name="sync_clientes" checked> Clientes</label>
                      <label><input type="checkbox" id="f_estoque" name="sync_estoque"> Estoque</label>
                      <label><input type="checkbox" id="f_vendas" name="sync_vendas" onchange="onVendasToggle()"> Vendas</label>
                      <label><input type="checkbox" id="f_financeiro" name="sync_financeiro"> Financeiro <span class="muted" style="font-size:11px">(obrigatorio com Vendas - sem isso a venda chega sem parcela)</span></label>
                      <label><input type="checkbox" id="f_compra" name="sync_compra"> Compras</label>
                      <label><input type="checkbox" id="f_cobranca" name="sync_cobranca"> Cobranca</label>
                      <label><input type="checkbox" id="f_plano_hist" name="sync_plano_historico"> Plano de historicos</label>
                      <label><input type="checkbox" id="f_os" name="sync_ordem_servico"> Ordens de servico <span class="muted" style="font-size:11px">(assistencia tecnica; precisa do ERP com O.S. do Arpa)</span></label>
                      <label><input type="checkbox" id="f_controla" name="controla_estoque"> Controla o estoque desta Loja</label>
                      <label><input type="checkbox" id="f_enabled" name="enabled" checked> Ativa</label>
                    </div>

                    <div style="margin-top:16px; display:flex; gap:10px; flex-wrap:wrap">
                      <button type="button" onclick="save()">Salvar</button>
                      <button type="button" class="secondary" data-act onclick="act('test', this)">Testar conexao</button>
                      <button type="button" class="secondary" onclick="resetForm()">Limpar</button>
                    </div>

                    <div id="deps_reason" class="message warnbox" style="display:none"></div>
                    <details class="dba" id="dbadetails">
                      <summary>&#9888; Preparar banco Arpa (requer credencial DBA)</summary>
                      <p class="muted">Usa uma credencial de administrador do Postgres do Arpa apenas para este comando. Nao e gravada. Deixe a Senha DBA em branco se esse Postgres usa <code>trust</code>/<code>peer</code> (sem senha).</p>
                      <div class="row2">
                        <div><label for="f_dbauser">Usuario DBA</label><input type="text" id="f_dbauser" name="dba_user" autocomplete="off" placeholder="postgres"></div>
                        <div><label for="f_dbapass">Senha DBA <span class="muted">(em branco = sem senha)</span></label><input type="password" id="f_dbapass" name="dba_password" autocomplete="off" placeholder="(em branco se trust/peer)"></div>
                      </div>
                      <div style="margin-top:10px; display:flex; gap:10px; flex-wrap:wrap">
                        <button type="button" class="secondary" data-act onclick="act('prepare-views', this)">Preparar views sync_export</button>
                      </div>
                      <label style="display:block; margin-top:6px"><input type="checkbox" id="f_views_auto" name="views_auto" checked> Deixar o agente atualizar as views sozinho nas proximas versoes <span class="muted">(cria o usuario <code>ararasuite_sync_ddl</code>: dono so do schema <code>sync_export</code>, le as tabelas do Arpa e nao grava em nenhuma; a senha e gerada e fica cifrada neste computador. Precisa da conexao salva.)</span></label>
                      <div id="views_auto_state" class="muted" style="margin-top:4px"></div>
                      <label class="muted" style="display:block; margin-top:6px"><input type="checkbox" id="f_force_views" name="force_views"> Forcar mesmo com o ERP desatualizado (nao recomendado: o ERP antigo grava os codigos do Arpa como cadastro novo)</label>
                      <div class="row2" style="margin-top:12px">
                        <div><label for="f_newrole">Novo usuario read-only</label><input type="text" id="f_newrole" name="new_role" autocomplete="off" placeholder="ararasuite_sync_ro"></div>
                        <div><label for="f_newrolepass">Senha do novo usuario</label><input type="password" id="f_newrolepass" name="new_role_password" autocomplete="off"></div>
                      </div>
                      <div style="margin-top:10px"><button type="button" class="secondary" data-act onclick="act('create-user', this)">Criar usuario read-only</button></div>
                    </details>
                  </form>
                  <div id="status"></div>
                </section>
              </main>
              <script>
                var CONNS = {{connectionsJson}};
                var DEPS = {{depsJson}};
                function showDeps(id){
                  var d = id ? DEPS[id] : null, box = document.getElementById('deps_reason'), det = document.getElementById('dbadetails');
                  if(d){ box.textContent = d.reason; box.className = 'message ' + (d.pausa ? 'warnbox' : 'infobox'); box.style.display = 'block'; if(d.dba){ det.open = true; } }
                  else { box.textContent = ''; box.style.display = 'none'; }
                }
                var LOJAS_EM_USO = {{lojasEmUsoJson}};
                var LOJAS = [];
                var TABELAS = null;

                function toggleEnabled(){
                  setStatus('Atualizando...', true);
                  var novoValor = {{(enabled ? "false" : "true")}};
                  fetch('/config/arpa/set-enabled', { method:'POST', body: new URLSearchParams({ enabled: novoValor.toString() }) })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ location.href = '/config/arpa?msg=' + encodeURIComponent(j.message || 'OK.'); })
                    .catch(function(e){ setStatus(String(e), false); });
                }

                function saveErpBatchSize(){
                  var v = parseInt(document.getElementById('erp_batch_size').value, 10);
                  var status = document.getElementById('erp_batch_status');
                  if(!v || v < 1 || v > 5000){ status.textContent = 'Informe um valor entre 1 e 5000.'; return; }
                  status.textContent = 'Salvando...';
                  var b = new URLSearchParams(); b.set('batch_size', v.toString());
                  fetch('/config/arpa/erp-batch-size', { method:'POST', body: b })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ status.textContent = j.message || (j.ok ? 'Salvo.' : 'Falha.'); })
                    .catch(function(e){ status.textContent = 'Falha: ' + e; });
                }

                // Empresa -> Estoque -> Tabela de preco, todos vindos do ERP
                // (GET /config/arpa/lojas), nunca digitados. A empresa filtra os
                // estoques e as tabelas (tabela sem empresa no ERP vale para todas);
                // quando sobra uma unica opcao ela ja vem selecionada. A empresa e
                // identificada pelo CNPJ dos estoques; as tabelas so trazem a razao
                // social, entao o filtro delas compara o nome.
                function norm(s){ return (s || '').trim().toLowerCase(); }
                function empresaKey(cnpj, nome){ var d = (cnpj || '').replace(/\D/g, ''); return d ? ('cnpj:' + d) : ('nome:' + norm(nome)); }
                function addOption(sel, value, text, disabled){ var o = document.createElement('option'); o.value = value; o.textContent = text; if(disabled){ o.disabled = true; } sel.appendChild(o); }
                // Texto da opcao com o id do ERP na frente ("01 - Emporio"); o value continua o nome.
                function comId(id, nome){ if(id === null || id === undefined || id === '') return nome; var s = String(id); return (s.length < 2 ? ('0' + s) : s) + ' - ' + nome; }

                var EMPRESAS = [];
                function buildEmpresas(){
                  var seen = {};
                  EMPRESAS = [];
                  LOJAS.forEach(function(l){
                    var key = empresaKey(l.empresa_cnpj, l.empresa_nome);
                    if(seen[key]) return;
                    seen[key] = true;
                    // id (empresa_id, contrato 2.18.0) so para exibicao; ERP antigo nao manda.
                    EMPRESAS.push({ key: key, id: l.empresa_id, cnpj: l.empresa_cnpj || '', nome: l.empresa_nome || '(sem empresa)' });
                  });
                  EMPRESAS.sort(function(a, b){ return a.nome.localeCompare(b.nome); });
                }
                function empresaAtual(){ var k = document.getElementById('f_empresa_select').value; return EMPRESAS.find(function(e){ return e.key === k; }) || null; }
                function setEmpresaFields(cnpj, nome){
                  document.getElementById('f_empresa_cnpj').value = cnpj || '';
                  document.getElementById('f_empresa_nome').value = nome || '';
                }

                function populateEmpresaSelect(savedCnpj, savedNome, selectedLoja, selectedTabela){
                  buildEmpresas();
                  var sel = document.getElementById('f_empresa_select');
                  sel.innerHTML = '';
                  addOption(sel, '', LOJAS.length ? 'Selecione a empresa...' : '(nao foi possivel consultar o ERP agora)');
                  EMPRESAS.forEach(function(e){ var rotulo = comId(e.id, e.nome); addOption(sel, e.key, e.cnpj ? (rotulo + ' — ' + e.cnpj) : rotulo); });

                  // Empresa da conexao em edicao: a salva; conexao antiga sem empresa salva
                  // usa a do estoque dela; nova com uma unica empresa no ERP ja vem escolhida.
                  var key = (savedCnpj || savedNome) ? empresaKey(savedCnpj, savedNome) : '';
                  if(!key && selectedLoja){
                    var lojaSalva = LOJAS.find(function(l){ return norm(l.nome) === norm(selectedLoja); });
                    if(lojaSalva){ key = empresaKey(lojaSalva.empresa_cnpj, lojaSalva.empresa_nome); }
                  }
                  if(!key && EMPRESAS.length === 1){ key = EMPRESAS[0].key; }
                  if(key && !EMPRESAS.some(function(e){ return e.key === key; }) && (savedCnpj || savedNome)){
                    addOption(sel, key, (savedNome || savedCnpj) + (LOJAS.length ? ' (nao encontrada no ERP)' : ''));
                  }
                  sel.value = key;
                  var e = empresaAtual();
                  setEmpresaFields(e ? e.cnpj : savedCnpj, e ? e.nome : savedNome);
                  populateLojaSelect(selectedLoja || '');
                  populateTabelaSelect(selectedTabela || '');
                }

                function onEmpresaChange(){
                  var e = empresaAtual();
                  setEmpresaFields(e ? e.cnpj : '', e ? e.nome : '');
                  populateLojaSelect('');
                  populateTabelaSelect('');
                }

                function lojasDaEmpresa(){
                  var key = document.getElementById('f_empresa_select').value;
                  if(!key) return [];
                  return LOJAS.filter(function(l){ return empresaKey(l.empresa_cnpj, l.empresa_nome) === key; });
                }

                function populateLojaSelect(selectedNome){
                  var sel = document.getElementById('f_loja_select');
                  sel.innerHTML = '';
                  var lojas = lojasDaEmpresa();
                  var temEmpresa = !!document.getElementById('f_empresa_select').value;
                  addOption(sel, '', !LOJAS.length ? '(nao foi possivel consultar o ERP agora)' : (temEmpresa ? 'Selecione a Loja/Estoque...' : 'Escolha a empresa primeiro'));
                  var currentId = document.getElementById('f_id').value;
                  function usoLocal(l){ return LOJAS_EM_USO.find(function(c){ return c.id !== currentId && norm(c.lojaCodigo) === norm(l.nome); }); }
                  lojas.forEach(function(l){
                    // Estoque ja vinculado: a conexao de outro SyncAgent (em_uso_por, do ERP) ou a
                    // outra conexao desta maquina (o ERP nao marca essas). Visivel, sem selecao, e
                    // nunca escolhido sozinho - senao o formulario de conexao nova ja abria com o
                    // estoque da conexao existente e o aviso "Ja vinculada".
                    var local = usoLocal(l);
                    var rotulo = comId(l.id, l.nome);
                    var texto = l.em_uso_por ? (rotulo + ' (em uso: ' + l.em_uso_por.conexao_nome + ' @ ' + l.em_uso_por.installation_label + ')')
                      : local ? (rotulo + ' (ja usado pela conexao "' + local.nome + '" - use Editar nela)') : rotulo;
                    addOption(sel, l.nome, texto, !!l.em_uso_por || !!local);
                  });
                  // Valor salvo que nao aparece na lista (ERP offline agora, ou estoque
                  // renomeado/apagado) continua visivel para editar os outros campos - o
                  // salvar recusa se o ERP disser que ele nao existe.
                  if(selectedNome && !lojas.some(function(l){ return l.nome === selectedNome; })){
                    addOption(sel, selectedNome, selectedNome + (LOJAS.length ? ' (nao encontrada nesta empresa - escolha outra)' : ''));
                  }
                  var livres = lojas.filter(function(l){ return !l.em_uso_por && !usoLocal(l); });
                  var valor = selectedNome || (livres.length === 1 ? livres[0].nome : '');
                  sel.value = valor;
                  document.getElementById('f_loja').value = valor;
                  var nomeField = document.getElementById('f_nome');
                  if(valor && !nomeField.value){ nomeField.value = valor; }
                  checkLojaDuplicada();
                }

                function onLojaSelectChange(){
                  var sel = document.getElementById('f_loja_select');
                  document.getElementById('f_loja').value = sel.value;
                  var nomeField = document.getElementById('f_nome');
                  if(sel.value && !nomeField.value){ nomeField.value = sel.value; }
                  checkLojaDuplicada();
                }

                function checkLojaDuplicada(){
                  var warn = document.getElementById('loja_warning');
                  var value = (document.getElementById('f_loja').value || '').trim().toLowerCase();
                  var currentId = document.getElementById('f_id').value;
                  if(!value){ warn.textContent = ''; return; }
                  var conflito = LOJAS_EM_USO.find(function(c){ return c.id !== currentId && (c.lojaCodigo||'').trim().toLowerCase() === value; });
                  warn.textContent = conflito ? ('Ja vinculada a conexao "' + conflito.nome + '".') : '';
                  warn.style.color = conflito ? '#b45309' : '#64748b';
                }

                function loadLojas(selectedNome, fallbackEmpresaCnpj, fallbackEmpresaNome, selectedTabela){
                  fetch('/config/arpa/lojas')
                    .then(function(r){ return r.json(); })
                    .then(function(j){
                      LOJAS = (j.ok && j.lojas) ? j.lojas : [];
                      TABELAS = (j.ok && j.tabelas_preco) ? j.tabelas_preco : null;
                      populateEmpresaSelect(fallbackEmpresaCnpj, fallbackEmpresaNome, selectedNome, selectedTabela);
                    })
                    .catch(function(){ LOJAS = []; TABELAS = null; populateEmpresaSelect(fallbackEmpresaCnpj, fallbackEmpresaNome, selectedNome, selectedTabela); });
                }

                // Tabela de preco do ERP que recebe custo/preco desta conexao: so as da
                // empresa escolhida (no ERP toda tabela tem empresa). Uma unica opcao ja
                // vem selecionada; com mais de uma no ERP a escolha e obrigatoria (o
                // coletor pausa a conexao ate isso).
                // TABELAS null = ERP antigo/offline: so mostra o valor ja salvo.
                function tabelaObrigatoria(){ return !!TABELAS && TABELAS.length > 1; }
                function tabelasDaEmpresa(){
                  var e = empresaAtual();
                  if(!TABELAS || !e) return [];
                  return TABELAS.filter(function(t){ return norm(t.empresa_nome) === norm(e.nome); });
                }
                function populateTabelaSelect(selected){
                  var row = document.getElementById('tabela_row');
                  var sel = document.getElementById('f_tabela');
                  var hint = document.getElementById('tabela_hint');
                  sel.innerHTML = '';
                  if(!TABELAS){
                    row.style.display = selected ? '' : 'none';
                    if(selected){ addOption(sel, selected, selected); }
                    hint.textContent = selected ? 'Nao foi possivel consultar as tabelas do ERP agora.' : '';
                    sel.value = selected;
                    return;
                  }
                  row.style.display = '';
                  var tabelas = tabelasDaEmpresa();
                  hint.style.color = '';
                  if(!empresaAtual() && LOJAS.length){
                    addOption(sel, '', 'Escolha a empresa primeiro');
                    hint.textContent = '';
                  } else if(!tabelas.length){
                    addOption(sel, '', 'Nenhuma tabela desta empresa');
                    hint.textContent = 'Esta empresa nao tem tabela de preco no ERP. Cadastre uma, ou informe a empresa na tabela existente (Produtos > Tabelas de Preco); sem isso o preco do Arpa nao e gravado.';
                    hint.style.color = '#b45309';
                  } else if(tabelas.length === 1){
                    hint.textContent = 'Unica tabela de preco disponivel; selecionada automaticamente.';
                  } else {
                    addOption(sel, '', 'Selecione a tabela de preco...');
                    hint.textContent = 'Obrigatorio: ha ' + tabelas.length + ' tabelas de preco para esta empresa. Sem escolher, esta conexao nao sincroniza.';
                    hint.style.color = '#b45309';
                  }
                  tabelas.forEach(function(t){ addOption(sel, t.nome, comId(t.id, t.nome)); });
                  if(selected && !TABELAS.some(function(t){ return norm(t.nome) === norm(selected); })){
                    addOption(sel, selected, selected + ' (nao existe mais no ERP)');
                  }
                  var match = tabelas.find(function(t){ return norm(t.nome) === norm(selected); })
                    || TABELAS.find(function(t){ return norm(t.nome) === norm(selected); });
                  if(match && tabelas.indexOf(match) < 0){ addOption(sel, match.nome, comId(match.id, match.nome) + ' (de outra empresa)'); }
                  sel.value = match ? match.nome : (selected || (tabelas.length === 1 ? tabelas[0].nome : ''));
                }

                var SYNCLOG_TIMER = null;
                var SYNCLOG_BASELINE = -1;
                var SYNCLOG_STARTED = false;
                var SYNCLOG_WAITS = 0;
                var SYNCDRAIN_TIMER = null;
                var SYNCDRAIN_BASELINE = 0;
                var SYNCDRAIN_TICKS = 0;
                var SYNCRUN_MAXPENDING = 0;
                var SYNCRUN_STATUS_INFLIGHT = false;

                // Fases de um ciclo, na ordem em que aparecem no log (ver Worker.cs).
                // "Re-sync sob demanda" so aparece quando o ERP pediu re-sync no
                // heartbeat anterior - por isso e opcional (nao trava a barra se
                // nunca aparecer).
                var SYNC_PHASES = [
                  { key: 'read', label: 'Leitura Arpa', match: /^(Conexao |  [A-Za-z])/ },
                  { key: 'dispatch', label: 'Envio ao ERP', match: /^Envio ao ERP:/ },
                  { key: 'resync', label: 'Re-sync sob demanda', match: /^Re-sync sob demanda:/, optional: true },
                  { key: 'snapshots', label: 'Snapshots do ERP', match: /\(do ERP\):/ },
                  { key: 'finish', label: 'Conclusao', match: /^(Sincronizacao concluida|Sincronizacao terminou com erro|Sincronizacao interrompida|Atualizacao do aplicativo iniciada)/ }
                ];

                function renderSteps(lines, running){
                  var el = document.getElementById('syncsteps');
                  var reached = {};
                  var order = [];
                  (lines || []).forEach(function(l){
                    SYNC_PHASES.forEach(function(p){
                      if(!p.match.test(l.message)) return;
                      if(order.indexOf(p.key) === -1) order.push(p.key);
                      var wasWarn = reached[p.key] === 'warn';
                      reached[p.key] = (wasWarn || l.level === 'warn') ? 'warn' : 'done';
                    });
                  });
                  var lastKey = order.length ? order[order.length - 1] : null;
                  el.innerHTML = SYNC_PHASES.filter(function(p){
                    return !p.optional || reached[p.key];
                  }).map(function(p){
                    var st = reached[p.key];
                    var cls = 'syncstep';
                    if(st === 'warn'){ cls += ' warn'; }
                    else if(st === 'done'){ cls += (p.key === lastKey && running) ? ' active' : ' done'; }
                    return '<span class="' + cls + '"><span class="dot"></span>' + p.label + '</span>';
                  }).join('');
                  return lastKey;
                }

                // Devolve a fase corrente (key de SYNC_PHASES) para a barra de
                // progresso do ciclo em andamento.
                function renderSyncLog(j){
                  var el = document.getElementById('synclog');
                  var phase = renderSteps(j.lines, j.running);
                  if(!j.lines || !j.lines.length){ el.textContent = SYNCLOG_STARTED ? '(sem linhas)' : 'Aguardando o agente iniciar a sincronizacao...'; return phase; }
                  el.innerHTML = j.lines.map(function(l){
                    var txt = l.at + '  ' + l.message;
                    var esc = txt.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');
                    return l.level === 'warn' ? '<span class="warn">' + esc + '</span>' : esc;
                  }).join('\n');
                  el.scrollTop = el.scrollHeight;
                  return phase;
                }

                function stopDrainPoll(){
                  if(SYNCDRAIN_TIMER){ clearInterval(SYNCDRAIN_TIMER); SYNCDRAIN_TIMER = null; }
                }

                function renderDrain(pending, deadLetter, running){
                  var box = document.getElementById('syncdrain');
                  var fill = document.getElementById('syncdrainfill');
                  var text = document.getElementById('syncdraintext');
                  box.hidden = false;
                  var pct = SYNCDRAIN_BASELINE > 0 ? Math.max(0, Math.min(100, 100 - (pending / SYNCDRAIN_BASELINE * 100))) : 100;
                  fill.style.width = pct.toFixed(0) + '%';
                  fill.className = 'drainbarfill' + (deadLetter > 0 ? ' warn' : '');
                  if(running && pending > 0){
                    text.textContent = 'Enviando ao ERP: ' + (SYNCDRAIN_BASELINE - pending) + ' de ' + SYNCDRAIN_BASELINE
                      + ' evento(s) confirmado(s) (' + pct.toFixed(0) + '%)'
                      + (deadLetter > 0 ? ' - ' + deadLetter + ' em dead-letter' : '') + '.';
                  } else if(pending <= 0){
                    text.textContent = deadLetter > 0
                      ? deadLetter + ' evento(s) foram para dead-letter - veja Logs.'
                      : 'Todos os eventos foram confirmados pelo ERP.';
                  } else {
                    text.textContent = pending + ' evento(s) ainda pendente(s) de confirmacao do ERP'
                      + (deadLetter > 0 ? ' (' + deadLetter + ' em dead-letter)' : '')
                      + ' - o agente continua enviando em lotes nos proximos ciclos automaticos.';
                  }
                }

                // O dispatcher manda no maximo um lote por ciclo (BatchSize do
                // ErpDispatcher). Um full-resync ou uma leitura grande pode deixar
                // milhares de eventos pendentes mesmo com o ciclo "concluido" - essa
                // barra continua acompanhando /status entre ciclos ate zerar, para
                // nao parecer que travou.
                function startDrainPoll(initialPending, initialDeadLetter){
                  stopDrainPoll();
                  if(!initialPending || initialPending <= 0){
                    // Se a barra ja acompanhou o ciclo, fecha em 100% em vez de sumir.
                    if(SYNCRUN_MAXPENDING > 0){ renderDrain(0, initialDeadLetter || 0); }
                    else { document.getElementById('syncdrain').hidden = true; }
                    return;
                  }
                  // Mantem a base do ciclo para a barra nao voltar a 0% ao terminar.
                  SYNCDRAIN_BASELINE = Math.max(initialPending, SYNCRUN_MAXPENDING);
                  SYNCDRAIN_TICKS = 0;
                  renderDrain(initialPending, initialDeadLetter || 0);
                  SYNCDRAIN_TIMER = setInterval(function(){
                    SYNCDRAIN_TICKS++;
                    fetch('/status').then(function(r){ return r.json(); }).then(function(s){
                      renderDrain(s.pending_outbox_events, s.dead_letter_events);
                      // ~15 min de acompanhamento client-side; depois disso o
                      // dashboard/status continuam validos, so paramos de sondar.
                      if(s.pending_outbox_events <= 0 || SYNCDRAIN_TICKS > 180){
                        stopDrainPoll();
                      }
                    }).catch(function(){ /* proxima tentativa segue o intervalo normal */ });
                  }, 5000);
                }

                // Barra durante o ciclo: na leitura do Arpa o total ainda e
                // desconhecido (barra animada + tamanho da fila); a partir do envio
                // ao ERP, o maior "pendente" visto no ciclo vira a base do percentual.
                function renderRunProgress(phase){
                  if(SYNCRUN_STATUS_INFLIGHT) return;
                  SYNCRUN_STATUS_INFLIGHT = true;
                  fetch('/status').then(function(r){ return r.json(); }).then(function(s){
                    var pending = s.pending_outbox_events || 0;
                    if(pending > SYNCRUN_MAXPENDING){ SYNCRUN_MAXPENDING = pending; }
                    if(!phase || phase === 'read'){
                      var fill = document.getElementById('syncdrainfill');
                      document.getElementById('syncdrain').hidden = false;
                      fill.className = 'drainbarfill indeterminate';
                      document.getElementById('syncdraintext').textContent =
                        'Lendo do Arpa... ' + pending + ' evento(s) na fila de envio ao ERP.';
                    } else {
                      SYNCDRAIN_BASELINE = SYNCRUN_MAXPENDING;
                      renderDrain(pending, s.dead_letter_events || 0, true);
                    }
                  }).catch(function(){ /* proxima poll tenta de novo */ })
                    .then(function(){ SYNCRUN_STATUS_INFLIGHT = false; });
                }

                function pollSyncLog(){
                  fetch('/config/arpa/sync-log').then(function(r){ return r.json(); }).then(function(j){
                    if(j.run_id > SYNCLOG_BASELINE){ SYNCLOG_STARTED = true; }
                    if(SYNCLOG_STARTED){
                      var phase = renderSyncLog(j);
                      if(j.running){ renderRunProgress(phase); }
                    }
                    else {
                      SYNCLOG_WAITS++;
                      document.getElementById('synclog').textContent =
                        SYNCLOG_WAITS > 40
                          ? 'O agente ainda nao comecou (pode haver outra sincronizacao em andamento). A tela continua acompanhando.'
                          : 'Aguardando o agente iniciar a sincronizacao...';
                    }
                    if(SYNCLOG_STARTED && !j.running){
                      clearInterval(SYNCLOG_TIMER); SYNCLOG_TIMER = null;
                      document.getElementById('synclogclose').hidden = false;
                      fetch('/status').then(function(r){ return r.json(); }).then(function(s){
                        startDrainPoll(s.pending_outbox_events, s.dead_letter_events);
                      }).catch(function(){ /* sem status agora, a barra so nao aparece */ });
                    }
                  }).catch(function(){ /* API pode cair momentaneamente; proxima poll tenta */ });
                }

                // Restaura o painel ao carregar/recarregar a pagina (ou ao voltar de
                // outra aba, ja que aqui cada aba e uma navegacao de pagina completa):
                // sem isso, uma sincronizacao em andamento ou recem-concluida (inclusive
                // disparada automaticamente por um ciclo agendado, nao so por clique)
                // ficava invisivel ate o operador clicar em "Sincronizar" de novo.
                function initSyncLogPanel(){
                  fetch('/config/arpa/sync-log').then(function(r){ return r.json(); }).then(function(j){
                    if(!j.lines || !j.lines.length){ return; }
                    SYNCLOG_BASELINE = j.run_id;
                    SYNCLOG_STARTED = true;
                    SYNCRUN_MAXPENDING = 0;
                    document.getElementById('synclogpanel').hidden = false;
                    var phase = renderSyncLog(j);
                    if(j.running){
                      renderRunProgress(phase);
                      document.getElementById('synclogclose').hidden = true;
                      if(SYNCLOG_TIMER){ clearInterval(SYNCLOG_TIMER); }
                      SYNCLOG_TIMER = setInterval(pollSyncLog, 1000);
                    } else {
                      document.getElementById('synclogclose').hidden = false;
                      fetch('/status').then(function(r){ return r.json(); }).then(function(s){
                        startDrainPoll(s.pending_outbox_events, s.dead_letter_events);
                      }).catch(function(){ /* sem status agora, a barra so nao aparece */ });
                    }
                  }).catch(function(){ /* API pode cair momentaneamente; painel so fica oculto */ });
                }

                function selectedEntityTypes(cssClass){
                  var boxes = document.querySelectorAll('input.' + cssClass);
                  return Array.prototype.slice.call(boxes).filter(function(b){ return b.checked; }).map(function(b){ return b.value; }).join(',');
                }
                function toggleAllEntityChecks(containerId){
                  var boxes = document.getElementById(containerId).querySelectorAll('input[type=checkbox]');
                  var allChecked = Array.prototype.every.call(boxes, function(b){ return b.checked; });
                  Array.prototype.forEach.call(boxes, function(b){ b.checked = !allChecked; });
                }

                function startSync(){
                  var entityTypes = selectedEntityTypes('sne');
                  if(!entityTypes){ alert('Selecione ao menos um tipo de dado em "Sincronizar agora".'); return; }
                  var panel = document.getElementById('synclogpanel');
                  panel.hidden = false;
                  document.getElementById('synclogclose').hidden = true;
                  document.getElementById('synclog').textContent = 'Solicitando sincronizacao...';
                  document.getElementById('syncsteps').innerHTML = '';
                  document.getElementById('syncdrain').hidden = true;
                  stopDrainPoll();
                  SYNCLOG_STARTED = false; SYNCLOG_WAITS = 0; SYNCRUN_MAXPENDING = 0;
                  panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
                  fetch('/config/arpa/sync-log').then(function(r){ return r.json(); }).then(function(j){
                    SYNCLOG_BASELINE = j.run_id;
                    var b = new URLSearchParams(); b.set('entity_types', entityTypes);
                    return fetch('/config/arpa/sync-now', { method:'POST', body: b });
                  }).then(function(){
                    if(SYNCLOG_TIMER){ clearInterval(SYNCLOG_TIMER); }
                    SYNCLOG_TIMER = setInterval(pollSyncLog, 1000);
                    pollSyncLog();
                  }).catch(function(e){ document.getElementById('synclog').textContent = 'Falha ao solicitar: ' + e; });
                }

                function onResyncScopeChange(id){
                  var scope = document.getElementById('resync_scope_' + id).value;
                  document.getElementById('resync_range_' + id).style.display = (scope === 'custom') ? 'inline' : 'none';
                }

                function fmtIsoDate(v){ var p = (v || '').split('-'); return p.length === 3 ? (p[2] + '/' + p[1] + '/' + p[0]) : v; }

                // Reenvio em andamento (job por conexao): trava o botao ate a leitura e o
                // envio ao ERP terminarem. O servidor tambem recusa (HTTP 409).
                var RESYNC_TIMER = null;
                function applyResyncStatus(jobs, lastFailures){
                  var byId = {}, lastById = {};
                  (jobs || []).forEach(function(j){ byId[j.id] = j; });
                  (lastFailures || []).forEach(function(l){ lastById[l.id] = l; });
                  document.querySelectorAll('[id^="resync_btn_"]').forEach(function(btn){
                    var id = btn.id.substring('resync_btn_'.length);
                    var job = byId[id];
                    var state = document.getElementById('resync_state_' + id);
                    var cancel = document.getElementById('resync_cancel_' + id);
                    btn.disabled = !!job;
                    btn.textContent = job ? 'Reenvio em andamento...' : 'Sincronizar tudo';
                    cancel.style.display = job ? 'inline-block' : 'none';
                    var last = lastById[id];
                    state.style.display = (job || last) ? 'block' : 'none';
                    state.textContent = job
                      ? ('Sincronizar tudo em andamento (' + job.period + ', iniciado ' + job.started_at + '): ' + job.phase_text + '.')
                      : (last ? last.message : '');
                  });
                  return (jobs || []).length > 0;
                }
                function loadResyncStatus(){
                  fetch('/config/arpa/resync-status').then(function(r){ return r.json(); }).then(function(j){
                    var active = applyResyncStatus(j.jobs, j.last_failures);
                    if(active && !RESYNC_TIMER){ RESYNC_TIMER = setInterval(loadResyncStatus, 5000); }
                    if(!active && RESYNC_TIMER){ clearInterval(RESYNC_TIMER); RESYNC_TIMER = null; }
                  }).catch(function(){});
                }

                function cancelResync(id){
                  if(!confirm('Cancelar o Sincronizar tudo desta conexao? O que ja foi lido continua na fila e segue para o ERP; o restante do periodo nao sera reenviado.')) return;
                  var b = new URLSearchParams(); b.set('id', id);
                  fetch('/config/arpa/cancel-resync', { method:'POST', body: b })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ alert(j.message || 'OK'); loadResyncStatus(); })
                    .catch(function(e){ alert('Falha: ' + e); });
                }

                function fullResync(id){
                  var scope = document.getElementById('resync_scope_' + id).value;
                  var since = document.getElementById('resync_date_' + id).value;
                  var until = document.getElementById('resync_until_' + id).value;
                  if(scope === 'custom'){
                    if(!since || !until){ alert('Escolha a data inicial e a data final.'); return; }
                    if(since > until){ alert('A data inicial deve ser anterior ou igual a data final.'); return; }
                  }
                  var scopeLabel = {
                    all: 'TODOS os dados (desde sempre)',
                    '3m': 'os dados dos ultimos 3 meses',
                    '1d': 'os dados de ontem e hoje',
                    custom: 'os dados de ' + fmtIsoDate(since) + ' a ' + fmtIsoDate(until)
                  }[scope] || 'os dados selecionados';
                  var entityTypes = selectedEntityTypes('re_' + id);
                  if(!entityTypes){ alert('Selecione ao menos um tipo de dado.'); return; }
                  if(!confirm('Re-enviar ' + scopeLabel + ' desta conexao ao ERP? Pode gerar muitos eventos. Ate terminar, outro Sincronizar tudo nesta conexao fica bloqueado.')) return;
                  var btn = document.getElementById('resync_btn_' + id);
                  btn.disabled = true;
                  var b = new URLSearchParams(); b.set('id', id); b.set('since_preset', scope); b.set('entity_types', entityTypes);
                  if(scope === 'custom'){ b.set('since_date', since); b.set('until_date', until); }
                  var baseline = null;
                  fetch('/config/arpa/sync-log').then(function(r){ return r.json(); }).then(function(j){
                    baseline = j.run_id;
                    return fetch('/config/arpa/full-resync', { method:'POST', body: b });
                  }).then(function(r){ return r.json(); }).then(function(j){
                    if(!j.ok){
                      // 409 (ja ha reenvio) ou dado invalido: nao abre o log como se tivesse iniciado.
                      alert(j.message || 'Nao foi possivel iniciar.');
                      btn.disabled = false;
                      loadResyncStatus();
                      return;
                    }
                    var panel = document.getElementById('synclogpanel');
                    panel.hidden = false;
                    document.getElementById('synclogclose').hidden = true;
                    document.getElementById('syncsteps').innerHTML = '';
                    document.getElementById('syncdrain').hidden = true;
                    stopDrainPoll();
                    SYNCLOG_STARTED = false; SYNCLOG_WAITS = 0; SYNCRUN_MAXPENDING = 0;
                    SYNCLOG_BASELINE = baseline;
                    panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
                    document.getElementById('synclog').textContent = (j.message || 'OK') + '\nAguardando o agente iniciar...';
                    if(SYNCLOG_TIMER){ clearInterval(SYNCLOG_TIMER); }
                    SYNCLOG_TIMER = setInterval(pollSyncLog, 1000);
                    pollSyncLog();
                    loadResyncStatus();
                  }).catch(function(e){ alert('Falha: ' + e); btn.disabled = false; });
                }
                loadResyncStatus();

                function closeSyncLog(){
                  if(SYNCLOG_TIMER){ clearInterval(SYNCLOG_TIMER); SYNCLOG_TIMER = null; }
                  stopDrainPoll();
                  document.getElementById('synclogpanel').hidden = true;
                }

                function onVendasToggle(){
                  var vendas = document.getElementById('f_vendas').checked;
                  var financeiro = document.getElementById('f_financeiro');
                  financeiro.disabled = vendas;
                  if(vendas){ financeiro.checked = true; }
                }
                function fd(){ return new URLSearchParams(new FormData(document.getElementById('connform'))); }
                function setStatus(t, ok){ var s=document.getElementById('status'); s.textContent=t; s.style.color = ok ? '#166534' : '#92400e'; }
                function resetForm(){ showDeps(null); document.getElementById('views_auto_state').textContent = ''; document.getElementById('connform').reset(); document.getElementById('f_id').value=''; document.getElementById('f_pass').placeholder=''; document.getElementById('formtitle').textContent='Adicionar conexao'; setStatus(''); loadLojas(); onVendasToggle(); }
                function editConn(id){
                  var c = CONNS[id]; if(!c) return;
                  document.getElementById('f_id').value = c.id;
                  document.getElementById('f_nome').value = c.nome || '';
                  loadLojas(c.lojaCodigo || '', c.empresaCnpj || '', c.empresaNome || '', c.tabelaPreco || '');
                  document.getElementById('f_host').value = c.host || '';
                  document.getElementById('f_port').value = c.port || 5432;
                  document.getElementById('f_db').value = c.database || '';
                  document.getElementById('f_user').value = c.username || '';
                  document.getElementById('f_pass').value = '';
                  document.getElementById('f_pass').placeholder = 'senha atual mantida - digite so para trocar';
                  document.getElementById('f_batch').value = c.batchSize || 5000;
                  document.getElementById('f_produtos').checked = !!c.syncProdutos;
                  document.getElementById('f_clientes').checked = !!c.syncClientes;
                  document.getElementById('f_estoque').checked = !!c.syncEstoque;
                  document.getElementById('f_vendas').checked = !!c.syncVendas;
                  document.getElementById('f_financeiro').checked = !!c.syncFinanceiro;
                  document.getElementById('f_compra').checked = !!c.syncCompra;
                  document.getElementById('f_cobranca').checked = !!c.syncCobranca;
                  document.getElementById('f_plano_hist').checked = !!c.syncPlanoHistorico;
                  document.getElementById('f_os').checked = !!c.syncOrdemServico;
                  document.getElementById('f_controla').checked = !!c.controlaEstoque;
                  document.getElementById('f_enabled').checked = !!c.enabled;
                  onVendasToggle();
                  document.getElementById('formtitle').textContent = 'Editar conexao: ' + (c.nome||'');
                  document.getElementById('views_auto_state').textContent = c.viewsAuto
                    ? 'Atualizacao automatica das views: LIGADA. Desmarque a opcao acima e rode Preparar views para desligar.'
                    : 'Atualizacao automatica das views: desligada. Rode Preparar views com a opcao acima marcada para ligar.';
                  showDeps(c.id);
                  window.scrollTo(0, document.getElementById('formtitle').offsetTop - 20);
                }
                function save(){
                  if(LOJAS.length && !document.getElementById('f_empresa_select').value){
                    setStatus('Escolha a empresa do ERP desta conexao.', false);
                    document.getElementById('f_empresa_select').focus();
                    return;
                  }
                  if(!document.getElementById('f_loja').value){
                    setStatus('Escolha o estoque (Loja) do ERP desta conexao.', false);
                    document.getElementById('f_loja_select').focus();
                    return;
                  }
                  if(tabelaObrigatoria() && document.getElementById('f_produtos').checked && !document.getElementById('f_tabela').value){
                    setStatus('Escolha a tabela de preco: o ERP tem mais de uma e esta conexao sincroniza produtos.', false);
                    document.getElementById('f_tabela').focus();
                    return;
                  }
                  setStatus('Salvando...', true);
                  fetch('/config/arpa/save', { method:'POST', body: fd() })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ if(j.ok){ location.href = '/config/arpa?msg=' + encodeURIComponent(j.message || 'Conexao salva.'); } else { setStatus(j.message || 'Falha ao salvar.', false); } })
                    .catch(function(e){ setStatus(String(e), false); });
                }
                // Uma acao por vez: o botao clicado fica inativo com spinner e os outros
                // botoes de acao (Testar, Preparar views, Criar usuario) travados ate a
                // resposta - evita clique duplo no meio do Preparar views. O servidor
                // tambem recusa um segundo Preparar views simultaneo.
                var ACT_LABELS = { 'prepare-views': 'Preparando views...', 'test': 'Testando...', 'create-user': 'Criando usuario...' };
                var actRunning = false;
                function act(a, btn){
                  if(actRunning) return;
                  actRunning = true;
                  var botoes = document.querySelectorAll('button[data-act]');
                  Array.prototype.forEach.call(botoes, function(b){ b.disabled = true; });
                  var original = btn ? btn.innerHTML : null;
                  if(btn){
                    btn.classList.add('busy');
                    btn.setAttribute('aria-busy', 'true');
                    btn.innerHTML = '<span class="spinner" aria-hidden="true"></span>' + (ACT_LABELS[a] || 'Executando...');
                  }
                  setStatus(a === 'prepare-views' ? 'Preparando as views no banco Arpa... aguarde, pode levar alguns minutos.' : 'Executando ' + a + '...', true);
                  fetch('/config/arpa/' + a, { method:'POST', body: fd() })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ setStatus(j.message || (j.ok ? 'OK.' : 'Falha.'), !!j.ok); })
                    .catch(function(e){ setStatus(String(e), false); })
                    .then(function(){
                      actRunning = false;
                      Array.prototype.forEach.call(botoes, function(b){ b.disabled = false; });
                      if(btn){ btn.classList.remove('busy'); btn.removeAttribute('aria-busy'); btn.innerHTML = original; }
                    });
                }
                function postAct(a, id){
                  var b = new URLSearchParams(); b.set('id', id);
                  fetch('/config/arpa/' + a, { method:'POST', body: b })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ location.href = '/config/arpa?msg=' + encodeURIComponent(j.message || 'OK.'); })
                    .catch(function(e){ setStatus(String(e), false); });
                }
                loadLojas();
                initSyncLogPanel();
                // Link "Preparar views" dos avisos (topo, esta pagina, bandeja):
                // /config/arpa?preparar=<id>#dbadetails abre a conexao no bloco DBA.
                (function(){
                  var m = /[?&]preparar=([^&#]+)/.exec(location.search);
                  if(!m) return;
                  var id = decodeURIComponent(m[1]);
                  if(!CONNS[id]) return;
                  editConn(id);
                  var det = document.getElementById('dbadetails');
                  det.open = true;
                  setTimeout(function(){
                    det.scrollIntoView({ behavior: 'smooth', block: 'start' });
                    var u = document.getElementById('f_dbauser'); if(u) u.focus({ preventScroll: true });
                  }, 250);
                })();
              </script>
            </body>
            </html>
            """;

        await WriteHtmlAsync(response, html, cancellationToken);
    }

    /// <summary>
    /// Lista de Lojas/Estoque cadastradas no ERP, para o formulario de
    /// conexao popular o campo "Loja/Estoque" como uma lista em vez de texto
    /// livre. Falha (offline, nao provisionado etc.) devolve <c>ok:false</c>
    /// com <c>error</c> — a tela cai para digitacao manual nesse caso.
    /// </summary>
    private async Task HandleConfigArpaLojasAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var result = await _arpaLojaListClient.FetchAsync(cancellationToken);
        if (!result.Succeeded)
        {
            await WriteJsonAsync(response, HttpStatusCode.OK, new { ok = false, error = result.Error }, cancellationToken);
            return;
        }

        await WriteJsonAsync(
            response,
            HttpStatusCode.OK,
            new
            {
                ok = true,
                lojas = result.Lojas!.Select(l => new { id = l.Id, nome = l.Nome, empresa_id = l.EmpresaId, empresa_nome = l.EmpresaNome, empresa_cnpj = l.EmpresaCnpj ?? string.Empty, em_uso_por = l.EmUsoPor is null ? null : new { conexao_nome = l.EmUsoPor.ConexaoNome, installation_label = l.EmUsoPor.InstallationLabel } }),
                // null = ERP anterior ao contrato 2.17.0: a tela esconde o campo.
                tabelas_preco = result.TabelasPreco?.Select(t => new { id = t.Id, nome = t.Nome, empresa_nome = t.EmpresaNome ?? string.Empty }),
            },
            cancellationToken);
    }

    /// <summary>
    /// Tela Dead-letter (1.6.59): resumo por tipo/motivo, encerramento dos superados
    /// (envio posterior da mesma entidade aceito pelo ERP) e o automatico opcional.
    /// </summary>
    private async Task HandleDeadLetterAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var path = context.Request.Url!.AbsolutePath;
        var method = context.Request.HttpMethod;

        if (method == "GET" && path == DeadLetterPath)
        {
            await WriteDeadLetterPageAsync(context.Response, cancellationToken);
            return;
        }

        if (method == "GET" && path == DeadLetterSummaryPath)
        {
            await WriteJsonAsync(context.Response, HttpStatusCode.OK, await BuildDeadLetterSummaryAsync(cancellationToken), cancellationToken);
            return;
        }

        if (method == "POST" && path == DeadLetterResolvePath)
        {
            if (!await DeadLetterResolveLock.WaitAsync(0, cancellationToken))
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.Conflict, new { ok = false, message = "Ja existe um encerramento em andamento. Aguarde terminar." }, cancellationToken);
                return;
            }

            try
            {
                var result = await _localStore.ResolveSupersededDeadLettersAsync(cancellationToken);
                if (!result.Supported)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.OK,
                        new { ok = false, supported = false, message = "O banco local ainda nao aceita o encerramento. Rode a rotina \"Habilitar encerramento de dead-letter\" em Configuracoes > Manutencao do banco local." },
                        cancellationToken);
                    return;
                }

                _logger.LogInformation("Dead-letter: {Count} encerrado(s) pela tela (superados).", result.Resolved);
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new
                    {
                        ok = true,
                        supported = true,
                        resolved = result.Resolved,
                        by_entity = result.ByEntity,
                        message = result.Resolved == 0
                            ? "Nenhum dead-letter superado para encerrar."
                            : $"{result.Resolved} dead-letter(s) encerrado(s). O historico continua em dead_letter_events.",
                    },
                    cancellationToken);
                return;
            }
            finally
            {
                DeadLetterResolveLock.Release();
            }
        }

        if (method == "POST" && path == DeadLetterAutoPath)
        {
            Dictionary<string, string> form;
            try
            {
                form = await ReadFormAsync(context.Request, MaxConfigFormBytes, cancellationToken);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = ex.Message }, cancellationToken);
                return;
            }

            var enabled = form.GetValueOrDefault("enabled", string.Empty).Trim() is "true" or "on" or "1";
            if (enabled && !await _localStore.SupportsDeadLetterResolutionAsync(cancellationToken))
            {
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = false, message = "Rode antes a rotina \"Habilitar encerramento de dead-letter\"." }, cancellationToken);
                return;
            }

            await _localStore.SetDeadLetterAutoResolveAsync(enabled, cancellationToken);
            await WriteJsonAsync(
                context.Response,
                HttpStatusCode.OK,
                new { ok = true, enabled, message = enabled ? "Encerramento automatico ligado: a cada ciclo os superados sao encerrados." : "Encerramento automatico desligado." },
                cancellationToken);
            return;
        }

        await WriteJsonAsync(context.Response, HttpStatusCode.MethodNotAllowed, new { ok = false, message = "Metodo nao permitido." }, cancellationToken);
    }

    private async Task<object> BuildDeadLetterSummaryAsync(CancellationToken cancellationToken)
    {
        var supported = await _localStore.SupportsDeadLetterResolutionAsync(cancellationToken);
        var auto = await _localStore.GetDeadLetterAutoResolveAsync(cancellationToken);
        var summary = await _localStore.GetDeadLetterSummaryAsync(cancellationToken);
        return new
        {
            ok = true,
            supported,
            auto_resolve = auto,
            routine_url = $"{ConfigLocalDbPath}?routine={LocalDbMaintenanceRunner.EnableDeadLetterResolutionKey}",
            open = summary.Open,
            superseded = summary.Superseded,
            resolved = summary.Resolved,
            total_groups = summary.TotalGroups,
            truncated = summary.TotalGroups > summary.Rows.Count,
            rows = summary.Rows.Select(r => new
            {
                source_system = r.SourceSystem,
                entity_type = r.EntityType,
                reason = r.Reason,
                open = r.Open,
                superseded = r.Superseded,
                resolved = r.Resolved,
                first = r.FirstCapturedAtUtc.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                last = r.LastCapturedAtUtc.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            }),
        };
    }

    private async Task WriteDeadLetterPageAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var html = $$"""
            <!doctype html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Dead-letter - AraraSuite Sync</title>
              <style>
                body { font-family: Segoe UI, Arial, sans-serif; margin: 32px; color: #1f2937; background: #f8fafc; }
                h1 { margin-bottom: 4px; font-size: 28px; }
                h2 { margin: 0 0 6px; font-size: 18px; }
                .muted { color: #64748b; margin: 0; }
                {{BaseStyles}}
                .panel { background: white; border: 1px solid #e2e8f0; border-radius: 8px; padding: 18px; margin: 16px 0; }
                .warnbox { border-color: #f59e0b; }
                .totals { display: flex; gap: 24px; flex-wrap: wrap; margin: 8px 0 12px; }
                .totals div { font-size: 14px; } .totals strong { font-size: 22px; display: block; }
                .tablewrap { overflow-x: auto; }
                table { width: 100%; border-collapse: collapse; font-size: 14px; }
                th, td { text-align: left; padding: 6px 8px; border-bottom: 1px solid #e2e8f0; vertical-align: top; }
                td.num, th.num { text-align: right; white-space: nowrap; }
                button { padding: 8px 14px; border-radius: 8px; border: 1px solid #2563eb; background: #2563eb; color: #fff; font-weight: 700; cursor: pointer; }
                button:disabled { opacity: .5; cursor: not-allowed; }
                .ok { color: #166534; } .warn { color: #92400e; }
                body.dark .ok { color: #4ade80; } body.dark .warn { color: #fbbf24; }
                #msg { margin-top: 10px; }
              </style>
            </head>
            <body>
              <main>
                <h1>Dead-letter</h1>
                <p class="muted">Eventos que o ERP recusou. Nada aqui e apagado: encerrar so marca como resolvido o que ja chegou certo ao ERP por um envio posterior.</p>
                {{LocalNavHtml(ConfigPath)}}
                <section class="panel warnbox" id="needroutine" hidden>
                  <h2>Falta habilitar o encerramento</h2>
                  <p class="muted">O banco local ainda nao aceita o status "resolvido". Rode a rotina <strong>Habilitar encerramento de dead-letter</strong> em <a id="routinelink" href="#">Configuracoes &rsaquo; Manutencao do banco local</a> (credencial admin do Postgres local, informada na hora). Ate la esta tela so mostra a previa.</p>
                </section>
                <section class="panel">
                  <div class="totals">
                    <div><strong id="t_open">-</strong>abertos</div>
                    <div><strong id="t_sup" class="ok">-</strong>superados (podem ser encerrados)</div>
                    <div><strong id="t_res">-</strong>ja encerrados</div>
                  </div>
                  <button type="button" id="resolvebtn" onclick="resolveSuperseded()" disabled>Encerrar superados</button>
                  <label style="margin-left:16px"><input type="checkbox" id="autochk" onchange="setAuto(this.checked)" disabled> Encerrar superados automaticamente a cada ciclo</label>
                  <div id="msg" class="muted"></div>
                </section>
                <section class="panel">
                  <h2>Por tipo e motivo</h2>
                  <p class="muted">Superado = existe um envio posterior da mesma entidade (mesma chave e loja) aceito pelo ERP. Vendas do PDV rejeitadas ficam de fora: use <strong>Reprocessar</strong> no Dashboard. O que continuar aberto e sem superado precisa corrigir a causa (ex.: atualizar o ERP) e reenviar.</p>
                  <div class="tablewrap">
                    <table>
                      <thead><tr><th>Origem</th><th>Tipo</th><th>Motivo</th><th class="num">Abertos</th><th class="num">Superados</th><th class="num">Encerrados</th><th>Periodo</th></tr></thead>
                      <tbody id="rows"><tr><td colspan="7" class="muted">Carregando...</td></tr></tbody>
                    </table>
                  </div>
                </section>
              </main>
              <script>
                var SUMMARY = null;
                function esc(s){ return String(s == null ? '' : s).replace(/[&<>"']/g, function(c){ return ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[c]; }); }
                function render(j){
                  SUMMARY = j;
                  document.getElementById('needroutine').hidden = !!j.supported;
                  document.getElementById('routinelink').href = j.routine_url;
                  document.getElementById('t_open').textContent = j.open;
                  document.getElementById('t_sup').textContent = j.superseded;
                  document.getElementById('t_res').textContent = j.resolved;
                  var btn = document.getElementById('resolvebtn');
                  btn.disabled = !j.supported || j.superseded <= 0;
                  btn.textContent = j.superseded > 0 ? ('Encerrar ' + j.superseded + ' superado(s)') : 'Nada para encerrar';
                  var chk = document.getElementById('autochk');
                  chk.disabled = !j.supported; chk.checked = !!j.auto_resolve;
                  var body = document.getElementById('rows');
                  if(!j.rows || !j.rows.length){ body.innerHTML = '<tr><td colspan="7" class="muted">Nenhum dead-letter.</td></tr>'; return; }
                  body.innerHTML = j.rows.map(function(r){
                    return '<tr><td>' + esc(r.source_system) + '</td><td>' + esc(r.entity_type) + '</td><td>' + esc(r.reason) + '</td>'
                      + '<td class="num">' + r.open + '</td><td class="num ok">' + r.superseded + '</td><td class="num">' + r.resolved + '</td>'
                      + '<td>' + esc(r.first) + (r.first !== r.last ? ' a ' + esc(r.last) : '') + '</td></tr>';
                  }).join('')
                    + (j.truncated ? '<tr><td colspan="7" class="muted">Mostrando ' + j.rows.length + ' de ' + j.total_groups + ' grupos (os de mais abertos primeiro). Os totais acima contam todos.</td></tr>' : '');
                }
                function load(){
                  return fetch('/dead-letter/summary').then(function(r){ return r.json(); }).then(render)
                    .catch(function(e){ document.getElementById('msg').textContent = 'Falha ao carregar: ' + e; });
                }
                function resolveSuperseded(){
                  if(!SUMMARY || SUMMARY.superseded <= 0) return;
                  var porTipo = {};
                  SUMMARY.rows.forEach(function(r){ if(r.superseded > 0){ porTipo[r.entity_type] = (porTipo[r.entity_type] || 0) + r.superseded; } });
                  var lista = Object.keys(porTipo).map(function(k){ return k + ': ' + porTipo[k]; }).join(', ')
                    + (SUMMARY.truncated ? ' (e outros fora da lista exibida)' : '');
                  if(!confirm('Encerrar ' + SUMMARY.superseded + ' dead-letter(s) ja superado(s) por envio posterior aceito pelo ERP?\n\n' + lista + '\n\nNada e apagado; o historico fica em dead_letter_events.')) return;
                  var btn = document.getElementById('resolvebtn'); btn.disabled = true;
                  fetch('/dead-letter/resolve-superseded', { method:'POST' })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ document.getElementById('msg').textContent = j.message || 'OK'; return load(); })
                    .catch(function(e){ document.getElementById('msg').textContent = 'Falha: ' + e; btn.disabled = false; });
                }
                function setAuto(on){
                  var b = new URLSearchParams(); b.set('enabled', on ? 'true' : 'false');
                  fetch('/dead-letter/auto', { method:'POST', body: b })
                    .then(function(r){ return r.json(); })
                    .then(function(j){ document.getElementById('msg').textContent = j.message || 'OK'; return load(); })
                    .catch(function(e){ document.getElementById('msg').textContent = 'Falha: ' + e; });
                }
                load();
              </script>
            </body>
            </html>
            """;

        await WriteHtmlAsync(response, html, cancellationToken);
    }

    /// <summary>Reenvio "Sincronizar tudo" em andamento por conexao (para a tela travar o botao).</summary>
    private async Task HandleConfigArpaResyncStatusAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        var jobs = new List<object>();
        var lastFailures = new List<object>();
        foreach (var connection in _arpaConnectionsStore.ReadAll())
        {
            var job = await _localStore.GetArpaResyncJobAsync(connection.Id, cancellationToken);
            if (job is not null)
            {
                jobs.Add((await DescribeResyncJobAsync(connection.Id, job, cancellationToken)).Payload);
                continue;
            }

            // Ultimo reenvio concluido que deixou entidades sem reenviar por erro.
            var last = await _localStore.GetArpaResyncLastResultAsync(connection.Id, cancellationToken);
            if (last?["failed_entities"] is JsonObject failed && failed.Count > 0)
            {
                var finished = DateTimeOffset.TryParse(last["finished_at_utc"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var f)
                    ? TimeZoneInfo.ConvertTime(f, TimeZoneInfo.Local).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)
                    : "-";
                lastFailures.Add(new
                {
                    id = connection.Id,
                    message = $"Ultimo Sincronizar tudo ({last["period"]}, concluido em {finished}) nao reenviou por erro: "
                        + string.Join("; ", failed.Select(kv => $"{kv.Key}: {kv.Value}")) + ". Corrija a causa e rode de novo so esses tipos.",
                });
            }
        }

        await WriteJsonAsync(response, HttpStatusCode.OK, new { ok = true, jobs, last_failures = lastFailures }, cancellationToken);
    }

    private async Task<(object Payload, string Message)> DescribeResyncJobAsync(string connectionId, ArpaResyncJob job, CancellationToken cancellationToken)
    {
        var pending = job.ReadingDone
            ? await _localStore.CountPendingArpaResyncEventsAsync(job.EntityTypes, job.StartedAtUtc, cancellationToken)
            : 0;
        var timeZone = TimeZoneInfo.Local;
        var phase = job.ReadingDone ? "sending" : "reading";
        var started = TimeZoneInfo.ConvertTime(job.StartedAtUtc, timeZone);
        var phaseText = job.ReadingDone
            ? $"{pending} evento(s) aguardando envio ao ERP"
            : $"lendo do Arpa ({job.DoneEntities.Count(job.EntityTypes.Contains)} de {job.EntityTypes.Count} tipo(s) concluido(s))";

        // Por que o reenvio nao avanca (a coleta da conexao nao roda nesses casos).
        if (!job.ReadingDone)
        {
            var block = _arpaConnectionBlocks.Snapshot.FirstOrDefault(b => b.ConnectionId == connectionId);
            if (!_arpaSettingsStore.IsEffectivelyEnabled())
            {
                phaseText += " - parado: coletor Arpa desativado";
            }
            else if (_arpaConnectionsStore.Get(connectionId) is { Enabled: false })
            {
                phaseText += " - parado: conexao inativa";
            }
            else if (block is not null)
            {
                phaseText += " - parado: conexao pausada (" + block.Reason + ")";
            }
        }

        if (job.FailedEntities.Count > 0)
        {
            phaseText += "; nao reenviado(s) por erro: " + string.Join(", ", job.FailedEntities.Keys.Order(StringComparer.Ordinal));
        }
        var message = $"Ja existe um Sincronizar tudo em andamento nesta conexao ({job.PeriodLabel(timeZone)}, iniciado em {started.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)}): {phaseText}. Aguarde terminar ou use \"Cancelar reenvio\".";
        var payload = new
        {
            id = connectionId,
            phase,
            phase_text = phaseText,
            period = job.PeriodLabel(timeZone),
            entity_types = job.EntityTypes,
            pending,
            started_at = started.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
            message,
        };
        return (payload, message);
    }

    private async Task WriteResyncRunningAsync(HttpListenerResponse response, string connectionId, ArpaResyncJob job, CancellationToken cancellationToken)
    {
        var (_, message) = await DescribeResyncJobAsync(connectionId, job, cancellationToken);
        await WriteJsonAsync(response, HttpStatusCode.Conflict, new { ok = false, running = true, message }, cancellationToken);
    }

    private async Task HandleConfigArpaPostAsync(HttpListenerContext context, string action, CancellationToken cancellationToken)
    {
        Dictionary<string, string> form;
        try
        {
            form = await ReadFormAsync(context.Request, MaxConfigFormBytes, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = ex.Message }, cancellationToken);
            return;
        }

        string V(string k) => form.GetValueOrDefault(k, string.Empty).Trim();
        bool B(string k) => form.ContainsKey(k) && form[k] is "on" or "true" or "1";
        int I(string k, int fallback) => int.TryParse(V(k), out var n) ? n : fallback;

        // "entity_types" vem como string separada por virgula (o parser de form aqui
        // e um Dictionary<string,string>, sem suporte a valores repetidos pra mesma
        // chave). Null = sem filtro (processa tudo, comportamento de antes desta
        // selecao existir) - tanto ausente quanto vazio quanto so ids desconhecidos.
        HashSet<string>? ParseEntityTypes(string key)
        {
            var raw = V(key);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var set = new HashSet<string>(
                raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(t => SyncContractValues.EntityTypes.Contains(t, StringComparer.OrdinalIgnoreCase)),
                StringComparer.OrdinalIgnoreCase);
            return set.Count == 0 ? null : set;
        }

        switch (action)
        {
            case "save":
            {
                if (string.IsNullOrWhiteSpace(V("nome")) || string.IsNullOrWhiteSpace(V("host")) || string.IsNullOrWhiteSpace(V("database")))
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "Nome, host e database sao obrigatorios." }, cancellationToken);
                    return;
                }

                var existing = string.IsNullOrWhiteSpace(V("id")) ? null : _arpaConnectionsStore.Get(V("id"));
                var lojaCodigo = V("loja_codigo");

                // Uma Loja/Estoque do ERP so pode estar vinculada a uma conexao Arpa por
                // vez - senao os dois lados escrevem estoque/vendas na mesma Loja e o
                // dado fica ambiguo sobre qual conexao e a fonte. Comparacao por nome
                // (case-insensitive), que e como o loja_codigo e resolvido no ERP.
                if (!string.IsNullOrWhiteSpace(lojaCodigo))
                {
                    var conflicting = _arpaConnectionsStore.ReadAll().FirstOrDefault(c =>
                        c.Id != (existing?.Id ?? string.Empty)
                        && !string.IsNullOrWhiteSpace(c.LojaCodigo)
                        && string.Equals(c.LojaCodigo.Trim(), lojaCodigo.Trim(), StringComparison.OrdinalIgnoreCase));

                    if (conflicting is not null)
                    {
                        await WriteJsonAsync(
                            context.Response,
                            HttpStatusCode.Conflict,
                            new { ok = false, message = $"A Loja/Estoque '{lojaCodigo}' ja esta vinculada a conexao '{conflicting.Nome}'. Cada Loja/Estoque so pode estar em uma conexao." },
                            cancellationToken);
                        return;
                    }
                }

                // ERP offline = so valem os checks locais (em_uso_por e tabela de preco
                // sao conferidos de novo pelo ERP/coletor quando ele voltar).
                ArpaLojaListFetchResult lojasResult;
                try
                {
                    lojasResult = await _arpaLojaListClient.FetchAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lojasResult = ArpaLojaListFetchResult.Failed(ex.GetType().Name);
                }

                var lojaError = ArpaLojaRule.ValidateForSave(
                    lojaCodigo,
                    existing?.LojaCodigo,
                    lojasResult.Succeeded ? lojasResult.Lojas : null);
                if (lojaError is not null)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = lojaError }, cancellationToken);
                    return;
                }

                var lojaDoErp = lojasResult.Succeeded
                    ? lojasResult.Lojas?.FirstOrDefault(l => string.Equals(l.Nome.Trim(), lojaCodigo.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;

                var tabelaPreco = V("tabela_preco");
                var tabelaBlock = ArpaTabelaPrecoRule.BlockReason(V("nome"), B("sync_produtos"), tabelaPreco, lojasResult.TabelasPreco);
                if (tabelaBlock is not null)
                {
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.BadRequest,
                        new { ok = false, message = "Escolha a tabela de preco: " + tabelaBlock },
                        cancellationToken);
                    return;
                }

                // Mesma regra, mas entre SyncAgents diferentes: o ERP informa em `em_uso_por`
                // se outra instalacao ja usa esta Loja.
                if (!string.IsNullOrWhiteSpace(lojaCodigo))
                {
                    var emUso = lojasResult.Lojas?.FirstOrDefault(l =>
                        l.EmUsoPor is not null
                        && string.Equals(l.Nome.Trim(), lojaCodigo.Trim(), StringComparison.OrdinalIgnoreCase))?.EmUsoPor;
                    if (emUso is not null)
                    {
                        await WriteJsonAsync(
                            context.Response,
                            HttpStatusCode.Conflict,
                            new { ok = false, message = $"A Loja/Estoque '{lojaCodigo}' ja esta sendo sincronizada pela conexao '{emUso.ConexaoNome}' do SyncAgent '{emUso.InstallationLabel}'." },
                            cancellationToken);
                        return;
                    }
                }

                var connection = new ArpaLocalConnection
                {
                    Id = V("id"),
                    Nome = V("nome"),
                    Host = V("host"),
                    Port = I("port", 5432),
                    Database = V("database"),
                    Username = V("username"),
                    // senha em branco no form de edicao mantem a atual
                    Password = string.IsNullOrEmpty(V("password")) && existing is not null ? existing.Password : V("password"),
                    LojaCodigo = lojaCodigo,
                    TabelaPreco = tabelaPreco,
                    // A empresa gravada e sempre a dona do estoque no ERP (a tela filtra os
                    // estoques pela empresa escolhida, mas um POST direto poderia divergir).
                    EmpresaCnpj = lojaDoErp is null ? V("empresa_cnpj") : lojaDoErp.EmpresaCnpj ?? string.Empty,
                    EmpresaNome = lojaDoErp is null ? V("empresa_nome") : lojaDoErp.EmpresaNome,
                    ControlaEstoque = B("controla_estoque"),
                    SyncProdutos = B("sync_produtos"),
                    SyncClientes = B("sync_clientes"),
                    SyncEstoque = B("sync_estoque"),
                    SyncVendas = B("sync_vendas"),
                    // Financeiro e obrigatorio junto de Vendas (ver comentario em
                    // ArpaLocalConnection.SyncFinanceiro) - forcado aqui tambem
                    // para o valor persistido refletir o que de fato sera
                    // coletado, mesmo se o POST vier direto da API sem passar
                    // pela UI (que ja desabilita o checkbox nesse caso).
                    SyncFinanceiro = B("sync_financeiro") || B("sync_vendas"),
                    SyncCompra = B("sync_compra"),
                    SyncCobranca = B("sync_cobranca"),
                    SyncPlanoHistorico = B("sync_plano_historico"),
                    SyncOrdemServico = B("sync_ordem_servico"),
                    BatchSize = I("batch_size", 5000),
                    Enabled = B("enabled"),
                    // Fora do formulario: so o "Preparar views" liga/desliga. Sem isto, salvar
                    // a conexao apagava o usuario das views e desligava a atualizacao automatica.
                    // Outro servidor/banco = outro Arpa: o usuario gravado nao vale la.
                    ViewsAutoUsername = MesmoBancoArpa(existing) ? existing!.ViewsAutoUsername : string.Empty,
                    ViewsAutoPassword = MesmoBancoArpa(existing) ? existing!.ViewsAutoPassword : string.Empty,
                };

                bool MesmoBancoArpa(ArpaLocalConnection? anterior) =>
                    anterior is not null
                    && string.Equals(anterior.Host.Trim(), V("host").Trim(), StringComparison.OrdinalIgnoreCase)
                    && anterior.Port == I("port", 5432)
                    && string.Equals(anterior.Database.Trim(), V("database").Trim(), StringComparison.Ordinal);

                var id = _arpaConnectionsStore.Upsert(connection);
                _manualSyncSignal.TrySignal();
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = true, id, message = "Conexao salva." }, cancellationToken);
                return;
            }

            case "delete":
            {
                var removed = _arpaConnectionsStore.Delete(V("id"));
                if (removed)
                {
                    await _localStore.DeleteArpaResyncJobAsync(V("id"), cancellationToken);
                    await _localStore.DeleteArpaResyncLastResultAsync(V("id"), cancellationToken);
                }

                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = removed, message = removed ? "Conexao removida." : "Conexao nao encontrada." }, cancellationToken);
                return;
            }

            case "set-enabled":
            {
                var enabled = B("enabled");
                _arpaSettingsStore.SetEnabledOverride(enabled);
                if (enabled)
                {
                    _manualSyncSignal.TrySignal();
                }

                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new { ok = true, message = enabled ? "Coletor Arpa ativado." : "Coletor Arpa desativado." },
                    cancellationToken);
                return;
            }

            case "sync-now":
            {
                var accepted = _manualSyncSignal.TrySignal(ParseEntityTypes("entity_types"));
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = true, accepted, message = accepted ? "Sincronizacao solicitada." : "Ja existe uma sincronizacao pendente." }, cancellationToken);
                return;
            }

            case "erp-batch-size":
            {
                var batchSize = I("batch_size", -1);
                if (batchSize is < 1 or > 5000)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "Informe um valor entre 1 e 5000." }, cancellationToken);
                    return;
                }

                _erpDispatcherSettingsStore.SetBatchSizeOverride(batchSize);
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = true, message = $"Tamanho do lote de envio ao ERP ajustado para {batchSize}." }, cancellationToken);
                return;
            }

            case "test":
            {
                // Na edicao de uma conexao existente a Senha vem em branco (nunca
                // vai para o navegador); usa a senha guardada para o teste, igual
                // ao "save". Senha vazia e permitida (Postgres do Arpa com
                // trust/peer) - o ArpaDdlRunner devolve mensagem clara se o
                // servidor exigir auth integrada do Windows.
                var existingForTest = string.IsNullOrWhiteSpace(V("id")) ? null : _arpaConnectionsStore.Get(V("id"));
                var testPassword = string.IsNullOrEmpty(V("password")) && existingForTest is not null
                    ? existingForTest.Password
                    : V("password");

                if (string.IsNullOrWhiteSpace(V("username")))
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = false, message = "Informe o usuario (read-only) para testar a conexao." }, cancellationToken);
                    return;
                }

                var result = await _arpaDdlRunner.TestConnectionAsync(
                    V("host"), I("port", 5432), V("database"), V("username"), testPassword,
                    B("sync_produtos"), B("sync_clientes"), B("sync_estoque"), B("sync_vendas"),
                    B("sync_financeiro") || B("sync_vendas"),
                    B("sync_compra"), B("sync_cobranca"), B("sync_plano_historico"),
                    cancellationToken,
                    needOrdensServico: B("sync_ordem_servico"),
                    needCatalogos: (B("sync_vendas") || B("sync_financeiro"))
                        && await _erpCompatibility.SupportsArpaVinculosAsync(cancellationToken));
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = result.Ok, message = result.Message }, cancellationToken);
                return;
            }

            case "prepare-views":
            {
                // Um Preparar views por vez (clique duplo, outra aba): o script recria
                // as views e da GRANT - duas execucoes simultaneas disputam os mesmos objetos.
                if (!await ArpaDdlRunner.PrepareViewsLock.WaitAsync(0, cancellationToken))
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.OK, new
                    {
                        ok = false,
                        message = "Ja existe um \"Preparar views\" em execucao. Aguarde ele terminar.",
                    }, cancellationToken);
                    return;
                }

                try
                {
                    // Senha DBA vazia e permitida (Arpa com trust/peer para o
                    // postgres, comum em instalacoes locais).
                    if (string.IsNullOrWhiteSpace(V("dba_user")))
                    {
                        await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "Informe o usuario DBA." }, cancellationToken);
                        return;
                    }

                    // Passa o usuario runtime da conexao (campo Usuario) para o
                    // PrepareViews ja conceder leitura das views a ele.
                    var runtimeUser = V("username");
                    if (string.IsNullOrWhiteSpace(runtimeUser) && !string.IsNullOrWhiteSpace(V("id")))
                    {
                        runtimeUser = _arpaConnectionsStore.Get(V("id"))?.Username;
                    }

                    // Protecao agente novo + ERP antigo (contrato 2.19.0): as views novas
                    // mandam o codigo do Arpa em especie/condicao/conta. O ERP antigo
                    // grava isso como cadastro novo pelo nome ("17", "26"...) e suja
                    // Especies/Condicoes. So aplica quando o ERP declara aceitar o
                    // catalogo; "forcar" existe para quem sabe o que esta fazendo.
                    if (!await _erpCompatibility.SupportsArpaVinculosAsync(cancellationToken) && !B("force_views"))
                    {
                        await WriteJsonAsync(context.Response, HttpStatusCode.OK, new
                        {
                            ok = false,
                            message = "Views NAO aplicadas: o ERP ainda nao foi atualizado para a versao com os vinculos da "
                                + "Conexao Arpa (contrato Sync 2.19.0). As views novas mandam o codigo do Arpa em especie, "
                                + "condicao e conta; o ERP antigo criaria cadastros com esses codigos como nome (\"17\", \"26\"...). "
                                + "Atualize o ERP primeiro e aguarde um ciclo de heartbeat. Para aplicar mesmo assim, marque "
                                + "\"Forcar mesmo com o ERP desatualizado\".",
                        }, cancellationToken);
                        return;
                    }

                    // Atualizacao automatica (SyncAgent 1.6.64): so com a conexao ja salva e
                    // apontando para este mesmo banco - e nela que o usuario das views fica gravado.
                    var salva = string.IsNullOrWhiteSpace(V("id")) ? null : _arpaConnectionsStore.Get(V("id"));
                    var mesmoBanco = salva is not null
                        && string.Equals(salva.Host.Trim(), V("host").Trim(), StringComparison.OrdinalIgnoreCase)
                        && salva.Port == I("port", 5432)
                        && string.Equals(salva.Database.Trim(), V("database").Trim(), StringComparison.Ordinal);
                    var querAuto = B("views_auto");

                    var result = await _arpaDdlRunner.PrepareViewsAsync(
                        V("host"), I("port", 5432), V("database"), V("dba_user"), V("dba_password"), runtimeUser, cancellationToken,
                        habilitarAtualizacaoAutomatica: querAuto && mesmoBanco);
                    var mensagem = result.Message;
                    if (result.Ok)
                    {
                        if (salva is not null && mesmoBanco && (result.AutoSenha is not null || (!querAuto && salva.ViewsAutoLigada)))
                        {
                            _arpaConnectionsStore.Upsert(salva with
                            {
                                ViewsAutoUsername = result.AutoUsuario ?? string.Empty,
                                ViewsAutoPassword = result.AutoSenha ?? string.Empty,
                            });
                            if (result.AutoSenha is null)
                            {
                                mensagem += " Atualizacao automatica das views desligada nesta conexao (o usuario continua no Arpa; remova-o pelo DBA se quiser).";
                            }
                        }
                        else if (querAuto && !mesmoBanco)
                        {
                            mensagem += " Atualizacao automatica NAO ligada: salve a conexao (com este servidor e banco) e rode Preparar views de novo.";
                        }

                        // O que mudou para tras nas views so chega com um reenvio completo:
                        // agenda o "Sincronizar tudo" dos tipos que a versao nova pede.
                        if (salva is not null)
                        {
                            var tipos = ArpaDdlRunner.TiposParaReenviar(result.VersaoAnterior);
                            if (tipos.Count > 0)
                            {
                                await ArpaViewsAutoUpdater.AgendarReenvioAsync(_localStore, salva.Id, tipos, cancellationToken);
                                mensagem += $" Sincronizar tudo agendado para: {string.Join(", ", tipos)} (comeca no proximo ciclo).";
                            }
                        }

                        // Reavalia as dependencias ja: o ciclo que comeca agora tira a pausa "Preparar views".
                        _manualSyncSignal.TrySignal();
                    }

                    await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = result.Ok, message = mensagem }, cancellationToken);
                    return;
                }
                finally
                {
                    ArpaDdlRunner.PrepareViewsLock.Release();
                }
            }

            case "full-resync":
            {
                var id = V("id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "Conexao nao informada." }, cancellationToken);
                    return;
                }

                var resyncConnection = _arpaConnectionsStore.Get(id);
                if (resyncConnection is null)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.NotFound, new { ok = false, message = "Conexao nao encontrada." }, cancellationToken);
                    return;
                }

                // Sem coleta, o reenvio nunca avancaria e a trava ficaria presa.
                if (!_arpaSettingsStore.IsEffectivelyEnabled())
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "O coletor Arpa esta desativado. Ative o coletor antes de usar Sincronizar tudo." }, cancellationToken);
                    return;
                }

                if (!resyncConnection.Enabled)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "A conexao esta inativa. Marque \"Ativa\" e salve antes de usar Sincronizar tudo." }, cancellationToken);
                    return;
                }

                // since_preset: "all" (default - todo o historico), "3m"/"1d" (janela
                // relativa a agora) ou "custom" (since_date e until_date, yyyy-MM-dd, dos
                // input type="date" do form; fim inclusivo). O periodo vira um job lido
                // com cursor proprio (ArpaResyncJob) - o watermark incremental fica intacto.
                var sincePreset = V("since_preset") is "3m" or "1d" or "custom" ? V("since_preset") : "all";
                var nowUtc = DateTimeOffset.UtcNow;
                DateTimeOffset fromUtc, toUtc;
                try
                {
                    DateOnly? sinceDate = DateOnly.TryParse(V("since_date"), CultureInfo.InvariantCulture, out var s) ? s : null;
                    DateOnly? untilDate = DateOnly.TryParse(V("until_date"), CultureInfo.InvariantCulture, out var u) ? u : null;
                    (fromUtc, toUtc) = ArpaResyncJob.ResolvePeriod(sincePreset, sinceDate, untilDate, nowUtc, TimeZoneInfo.Local);
                }
                catch (ArgumentException ex)
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = ex.Message }, cancellationToken);
                    return;
                }

                var selected = ParseEntityTypes("entity_types");
                var entityTypes = SyncContractValues.EntityTypes
                    .Where(t => selected is null || selected.Contains(t))
                    .ToList();

                await ResyncStartLock.WaitAsync(cancellationToken);
                try
                {
                    var running = await _localStore.GetArpaResyncJobAsync(id, cancellationToken);
                    if (running is not null)
                    {
                        await WriteResyncRunningAsync(context.Response, id, running, cancellationToken);
                        return;
                    }

                    var generation = await _localStore.BumpArpaResyncGenerationAsync(id, cancellationToken);
                    var job = new ArpaResyncJob
                    {
                        Generation = generation,
                        Preset = sincePreset,
                        FromUtc = fromUtc,
                        ToUtc = toUtc,
                        EntityTypes = entityTypes,
                        StartedAtUtc = nowUtc,
                    };

                    var existing = await _localStore.TryStartArpaResyncJobAsync(id, job, cancellationToken);
                    if (existing is not null)
                    {
                        await WriteResyncRunningAsync(context.Response, id, existing, cancellationToken);
                        return;
                    }

                    _manualSyncSignal.TrySignal();
                    await WriteJsonAsync(
                        context.Response,
                        HttpStatusCode.OK,
                        new { ok = true, message = $"Sincronizar tudo iniciado: {job.PeriodLabel(TimeZoneInfo.Local)} (geracao {generation}). A coleta le esse periodo desta conexao e reenvia ao ERP; outro Sincronizar tudo nesta conexao fica bloqueado ate o envio terminar." },
                        cancellationToken);
                    return;
                }
                finally
                {
                    ResyncStartLock.Release();
                }
            }

            case "cancel-resync":
            {
                var id = V("id");
                var cancelled = !string.IsNullOrWhiteSpace(id) && await _localStore.DeleteArpaResyncJobAsync(id, cancellationToken);
                await WriteJsonAsync(
                    context.Response,
                    HttpStatusCode.OK,
                    new { ok = cancelled, message = cancelled ? "Reenvio cancelado. Os eventos ja lidos continuam na fila e seguem para o ERP." : "Nenhum reenvio em andamento nesta conexao." },
                    cancellationToken);
                return;
            }

            case "create-user":
            {
                if (string.IsNullOrWhiteSpace(V("dba_user")))
                {
                    await WriteJsonAsync(context.Response, HttpStatusCode.BadRequest, new { ok = false, message = "Informe o usuario DBA." }, cancellationToken);
                    return;
                }

                var result = await _arpaDdlRunner.CreateReadonlyUserAsync(
                    V("host"), I("port", 5432), V("database"), V("dba_user"), V("dba_password"),
                    V("new_role"), V("new_role_password"), cancellationToken);
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, new { ok = result.Ok, message = result.Message }, cancellationToken);
                return;
            }

            default:
                await WriteJsonAsync(context.Response, HttpStatusCode.NotFound, new { ok = false, message = "Acao desconhecida." }, cancellationToken);
                return;
        }
    }

    private const int MaxUpdateNowBodyBytes = 4096;

    /// <summary>
    /// Le o corpo JSON de POST /update-now: <c>{"version": "X.Y.Z"}</c>, a
    /// versao que o usuario escolheu na lista mostrada por GET /update-check.
    /// Corpo vazio/ausente retorna null (tratado como erro pelo chamador,
    /// nao aqui) — mantem a mesma convencao de erro dos outros handlers
    /// (BadRequest com mensagem, nunca 500).
    /// </summary>
    private static async Task<string?> ReadUpdateNowVersionAsync(
        HttpListenerRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength64 > MaxUpdateNowBodyBytes)
        {
            throw new InvalidOperationException("Corpo da requisicao excedeu o tamanho maximo aceito.");
        }

        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(body) > MaxUpdateNowBodyBytes)
        {
            throw new InvalidOperationException("Corpo da requisicao excedeu o tamanho maximo aceito.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Corpo deve ser um JSON valido: {\"version\": \"X.Y.Z\"}.");
        }

        return node?["version"]?.GetValue<string>();
    }

    private static async Task<DateTimeOffset?> ReadScheduledAtAsync(
        HttpListenerRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength64 > MaxUpdateNowBodyBytes)
        {
            throw new InvalidOperationException("Corpo da requisicao excedeu o tamanho maximo aceito.");
        }

        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(body) > MaxUpdateNowBodyBytes)
        {
            throw new InvalidOperationException("Corpo da requisicao excedeu o tamanho maximo aceito.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Corpo deve ser um JSON valido: {\"scheduled_at\": \"<ISO 8601>\"}.");
        }

        var raw = node?["scheduled_at"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(raw, out var parsed))
        {
            throw new InvalidOperationException("scheduled_at deve ser uma data/hora ISO 8601 valida.");
        }

        return parsed;
    }

    private static Task<Dictionary<string, string>> ReadFormAsync(
        HttpListenerRequest request,
        CancellationToken cancellationToken)
        => ReadFormAsync(request, MaxSetupFormBytes, cancellationToken);

    private static async Task<Dictionary<string, string>> ReadFormAsync(
        HttpListenerRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength64 > maxBytes)
        {
            throw new InvalidOperationException("Form body exceeded the maximum accepted size.");
        }

        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (Encoding.UTF8.GetByteCount(body) > maxBytes)
        {
            throw new InvalidOperationException("Form body exceeded the maximum accepted size.");
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var keyValue = part.Split('=', 2);
            var key = WebUtility.UrlDecode(keyValue[0].Replace("+", " ", StringComparison.Ordinal));
            var value = keyValue.Length > 1
                ? WebUtility.UrlDecode(keyValue[1].Replace("+", " ", StringComparison.Ordinal))
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(key))
            {
                values[key] = value;
            }
        }

        return values;
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        object body,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        AddNoStoreHeaders(response);
        response.ContentLength64 = bytes.Length;

        await response.OutputStream.WriteAsync(bytes, cancellationToken);
        response.Close();
    }

    private static void AddNoStoreHeaders(HttpListenerResponse response)
    {
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Pragma"] = "no-cache";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static string BaseStyles => """
                /* Largura padrao de todas as paginas do dashboard local: uma unica regra
                   aqui em vez de repetida em cada pagina (BaseStyles entra nas 7), com
                   respiro lateral menor em telas estreitas em vez de fixo. */
                main { max-width: 1180px; margin: 0 auto; width: 100%; box-sizing: border-box; }
                @media (max-width: 640px) {
                  body { margin: 16px; }
                }
                .local-nav { display: flex; gap: 8px; margin: 16px 0 24px; flex-wrap: wrap; align-items: center; }
                .local-nav a { display: inline-flex; align-items: center; min-height: 34px; padding: 8px 12px; border: 1px solid #cbd5e1; border-radius: 8px; background: #ffffff; color: #334155; text-decoration: none; font-size: 14px; font-weight: 700; line-height: 1; box-shadow: 0 1px 1px rgba(15, 23, 42, 0.04); }
                .local-nav a:hover { background: #eff6ff; border-color: #93c5fd; color: #1d4ed8; text-decoration: none; }
                .local-nav a.active { background: #2563eb; border-color: #2563eb; color: #ffffff; }
                .local-nav a.active:hover { background: #1d4ed8; border-color: #1d4ed8; color: #ffffff; }
                .theme-toggle { display: inline-flex; align-items: center; gap: 6px; min-height: 34px; padding: 8px 12px; border: 1px solid #cbd5e1; border-radius: 8px; background: #ffffff; color: #334155; font-size: 14px; font-weight: 700; line-height: 1; cursor: pointer; margin-left: auto; }
                .theme-toggle:hover { background: #eff6ff; border-color: #93c5fd; color: #1d4ed8; }

                /* Transicao de troca de pagina: a pagina que entra sempre recebe um
                   fade-in leve; o clique num link de navegacao (ver script em
                   LocalNavHtml) aplica "page-leaving" antes de navegar, fazendo a
                   pagina atual esmaecer primeiro. Sem isso, a troca entre paginas
                   (larguras agora iguais) ficava seca/abrupta. */
                body { animation: local-page-in .22s ease-out; }
                body.page-leaving { animation: local-page-out .12s ease-in forwards; }
                @keyframes local-page-in { from { opacity: 0; transform: translateY(6px); } to { opacity: 1; transform: none; } }
                @keyframes local-page-out { from { opacity: 1; } to { opacity: 0; } }
                @media (prefers-reduced-motion: reduce) {
                  body, body.page-leaving { animation: none; }
                }
                @media (max-width: 520px) {
                  .local-nav { gap: 6px; }
                  .local-nav a { flex: 1 1 calc(50% - 6px); justify-content: center; }
                  .theme-toggle { margin-left: 0; flex: 1 1 100%; justify-content: center; }
                }

                /* Modo escuro: cobre os elementos comuns entre as paginas do dashboard local
                   (paineis, tabelas, formularios, nav, mensagens). Ligado via classe "dark" no
                   <body>, alternada pelo botao no LocalNavHtml e lembrada em localStorage. */
                body.dark { background: #0f172a; color: #e2e8f0; }
                body.dark h1, body.dark h2, body.dark h3 { color: #f1f5f9; }
                body.dark .muted { color: #94a3b8; }
                body.dark a { color: #60a5fa; }
                body.dark .panel, body.dark .card { background: #1e293b; border-color: #334155; }
                /* Tabela da Ajuda ("Ativacao com o ERP e erros comuns" etc.) tem
                   background: white proprio - sem isto ficava branca no tema escuro. */
                body.dark table { color: #e2e8f0; background: transparent; }
                body.dark th, body.dark td { border-color: #334155; }
                body.dark th { color: #94a3b8; }
                body.dark input[type=text], body.dark input[type=password], body.dark input[type=number],
                body.dark input[type=date], body.dark input[type=url], body.dark input:not([type]),
                body.dark select, body.dark textarea {
                  background: #0f172a; border-color: #475569; color: #e2e8f0;
                }
                body.dark label { color: #94a3b8; }
                body.dark pre, body.dark code { background: #020617; color: #e2e8f0; }
                body.dark .local-nav a, body.dark .theme-toggle { background: #1e293b; border-color: #475569; color: #cbd5e1; }
                body.dark .local-nav a:hover, body.dark .theme-toggle:hover { background: #334155; border-color: #64748b; color: #ffffff; }
                body.dark .local-nav a.active { background: #2563eb; border-color: #2563eb; color: #ffffff; }
                body.dark button.secondary { background: #475569; }
                body.dark button.mini { background: #1e3a8a; color: #bfdbfe; }
                body.dark button.mini.danger { background: #7f1d1d; color: #fecaca; }
                body.dark .okbox { background: #14532d; color: #bbf7d0; }
                body.dark .warnbox { background: #78350f; color: #fde68a; }
                body.dark .infobox { background: #0c4a6e; color: #bae6fd; }
                body.dark summary { color: #e2e8f0; }
                body.dark details { border-color: #334155; }
                body.dark details.dba { background: #422006; border-color: #d97706; }
                body.dark details.dba > summary { color: #fde68a; }
                body.dark .depbadge.pausa { background: #78350f; color: #fde68a; }
                body.dark .depbadge.aviso { background: #334155; color: #cbd5e1; }
                body.dark .pill { background: #334155; color: #e2e8f0; }
                body.dark .syncstep { background: #334155; color: #94a3b8; }
                body.dark .syncstep.active { background: #1e3a8a; color: #bfdbfe; }
                body.dark .syncstep.done { background: #14532d; color: #bbf7d0; }
                body.dark .syncstep.warn { background: #78350f; color: #fde68a; }
                body.dark .drainbar { background: #334155; }
                body.dark .ok { color: #4ade80; }
                body.dark .warn { color: #fbbf24; }
                """;

    private static string LocalNavHtml(string activePath)
    {
        return $$"""
                <nav class="local-nav" aria-label="Navegacao local">
                  {{LocalNavLink(DashboardPath, "Dashboard", activePath)}}
                  {{LocalNavLink(SetupPath, "Ativacao", activePath)}}
                  {{LocalNavLink(ConfigPath, "Configuracoes", activePath)}}
                  {{LocalNavLink(LogsPath, "Logs", activePath)}}
                  {{LocalNavLink(HelpPath, "Ajuda", activePath)}}
                  {{LocalNavLink(StatusPath, "JSON tecnico", activePath)}}
                  <button type="button" id="themetoggle" class="theme-toggle" onclick="toggleTheme()"></button>
                </nav>
                <script>
                  (function(){
                    var KEY = 'sync-dashboard-theme';
                    function applyTheme(theme){
                      document.body.classList.toggle('dark', theme === 'dark');
                      var btn = document.getElementById('themetoggle');
                      if(btn){ btn.textContent = theme === 'dark' ? 'Claro' : 'Escuro'; }
                    }
                    window.toggleTheme = function(){
                      var next = document.body.classList.contains('dark') ? 'light' : 'dark';
                      try { localStorage.setItem(KEY, next); } catch(e) { /* sem storage disponivel, so nao lembra na proxima visita */ }
                      applyTheme(next);
                    };
                    var saved = 'light';
                    try { saved = localStorage.getItem(KEY) || 'light'; } catch(e) { /* idem */ }
                    applyTheme(saved);

                    document.querySelectorAll('.local-nav a').forEach(function(link){
                      link.addEventListener('click', function(e){
                        if (link.classList.contains('active') || e.defaultPrevented || e.button !== 0
                          || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) { return; }
                        e.preventDefault();
                        document.body.classList.add('page-leaving');
                        setTimeout(function(){ window.location.href = link.href; }, 110);
                      });
                    });
                  })();
                </script>
                """;
    }

    private static string LocalNavLink(string path, string label, string activePath)
    {
        var isActive = string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase);
        var activeClass = isActive ? " class=\"active\" aria-current=\"page\"" : string.Empty;
        return $"<a href=\"{Html(path)}\"{activeClass}>{Html(label)}</a>";
    }

    private static string Html(string value)
    {
        return WebUtility.HtmlEncode(value);
    }

    private static readonly (string EntityType, string Label)[] EntityTypeLabels =
    [
        ("cliente", "Clientes"),
        ("produto", "Produtos"),
        ("estoque", "Estoque"),
        ("venda", "Vendas"),
        ("financeiro", "Financeiro"),
        ("compra", "Compras"),
        ("cobranca", "Cobranca"),
        ("plano_historico", "Plano-hist"),
        ("catalogo", "Cadastros"),
        ("ordem_servico", "OS"),
    ];

    /// <summary>Grupo de checkboxes de tipo de entidade (produtos, vendas, etc.),
    /// reutilizado tanto no painel global "Sincronizar agora" quanto por linha de
    /// conexao em "Sincronizar tudo". Todas marcadas por padrao — se o usuario nao
    /// mexer em nada, o comportamento e identico ao de antes desta selecao existir
    /// (processa tudo que estiver com o toggle ligado na conexao).</summary>
    private static string BuildEntityTypeChecksHtml(string containerId, string cssClass, bool compact = false)
    {
        var sizeClass = compact ? " mini" : "";
        var items = string.Join("\n", EntityTypeLabels.Select(e =>
            $"""<label><input type="checkbox" class="{cssClass}{sizeClass}" value="{e.EntityType}" checked> {Html(e.Label)}</label>"""));

        return $"""
            <div class="checks" id="{containerId}">
              {items}
            </div>
            <button type="button" class="mini" onclick="toggleAllEntityChecks('{containerId}')">Selecionar/Desmarcar tudo</button>
            """;
    }

    private static string FormatHeartbeat(LocalSyncStoreStatus storeStatus)
    {
        if (storeStatus.LastHeartbeatAtUtc is null)
        {
            return "-";
        }

        var status = storeStatus.LastHeartbeatSucceeded == true ? "ok" : "falhou";
        return $"{status} / {storeStatus.LastHeartbeatConnectivity ?? "-"}";
    }

    private static string FormatReconciliation(LocalSyncStoreStatus storeStatus)
    {
        if (storeStatus.LastReconciliationId is null)
        {
            return "-";
        }

        var completedAt = storeStatus.LastReconciliationCompletedAtUtc?.ToLocalTime().ToString("dd/MM HH:mm") ?? "-";
        return $"{storeStatus.LastReconciliationStatus ?? "-"} / {completedAt}";
    }

    private static string FormatTaskType(string taskType)
    {
        return taskType switch
        {
            "dispatcher" => "Envio ERP",
            "reconciliation" => "Reconciliacao",
            "pdv_operator_snapshot" => "Operadores PDV",
            "pdv_product_snapshot" => "Produtos PDV",
            "pdv_payment_methods_snapshot" => "Pagamentos PDV",
            _ => taskType
        };
    }

    private static string FormatTaskDetails(LocalTaskLogEntry entry)
    {
        if (entry.TaskType != "dispatcher")
        {
            return $"<pre>{Html(entry.Details.ToJsonString(JsonOptions))}</pre>";
        }

        var details = entry.Details.AsObject();
        var summary = new StringBuilder();
        summary.Append("<div class=\"summary\">");
        AppendPill(summary, "Eventos", details["events"]);
        AppendPill(summary, "Aceitos", details["accepted"]);
        AppendPill(summary, "Rejeitados", details["rejected"]);
        AppendPill(summary, "HTTP", details["http_status"]);
        summary.Append("</div>");

        var records = details["affected_records"]?.AsArray();
        if (records is null || records.Count == 0)
        {
            summary.Append("<p class=\"muted\">Sem registros afetados gravados para esta operacao.</p>");
            return summary.ToString();
        }

        var limit = details["affected_records_limit"]?.GetValue<int?>() ?? records.Count;
        summary.Append($"""
            <div class="muted">Amostra dos registros alterados nesta operacao. Limite exibido: {limit}.</div>
            <div class="records">
              <table>
                <thead>
                  <tr><th>Entidade</th><th>Chave</th><th>Evento</th><th>Status</th><th>Ocorrido em</th><th>Trace</th></tr>
                </thead>
                <tbody>
            """);

        foreach (var recordNode in records)
        {
            var record = recordNode?.AsObject();
            if (record is null)
            {
                continue;
            }

            summary.Append($"""
                <tr>
                  <td>{Html(ReadJsonString(record, "entity_type"))}</td>
                  <td>{Html(ReadJsonString(record, "entity_key"))}</td>
                  <td>{Html(ReadJsonString(record, "event_type"))}</td>
                  <td>{Html(ReadJsonString(record, "status"))}</td>
                  <td>{Html(FormatOptionalDate(ReadJsonString(record, "occurred_at_utc")))}</td>
                  <td>{Html(ReadJsonString(record, "trace_id"))}</td>
                </tr>
                """);
        }

        summary.Append("""
                </tbody>
              </table>
            </div>
            """);

        return summary.ToString();
    }

    /// <summary>
    /// Escapa o texto do aviso normalmente, exceto pelo caminho literal
    /// "/config/local-db?routine=..." embutido por BuildConfigWarningsAsync,
    /// que vira um &lt;a&gt; clicavel - unico link hoje esperado dentro de um
    /// aviso de config_warnings, entao nao precisa de um parser generico.
    /// </summary>
    private static string LinkifyLocalDbPath(string warning)
    {
        const string marker = ConfigLocalDbPath + "?routine=";
        var markerIndex = warning.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return Html(warning);
        }

        var pathEnd = markerIndex + marker.Length;
        while (pathEnd < warning.Length && (char.IsLetterOrDigit(warning[pathEnd]) || warning[pathEnd] == '_'))
        {
            pathEnd++;
        }

        var before = warning[..markerIndex];
        var path = warning[markerIndex..pathEnd];
        var after = warning[pathEnd..];
        return $"""{Html(before)}<a href="{Html(path)}">{Html(path)}</a>{Html(after)}""";
    }

    /// <summary>Motivo (texto do aviso) -> conexao, para os avisos de dependencia virarem link.</summary>
    private IReadOnlyDictionary<string, string> DependencyReasonToConnection()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in _arpaConnectionBlocks.WarningsSnapshot.Concat(
            _arpaConnectionBlocks.Snapshot.Where(b => b.Kinds.HasFlag(ArpaBlockKind.Dependencias))))
        {
            map[b.Reason] = b.ConnectionId;
        }

        return map;
    }

    private static string BuildConfigWarningsHtml(
        IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, string>? dependencyReasonToConnection = null)
    {
        if (warnings.Count == 0)
        {
            return string.Empty;
        }

        var items = new StringBuilder();
        foreach (var warning in warnings)
        {
            var html = LinkifyLocalDbPath(warning);
            if (dependencyReasonToConnection is not null
                && dependencyReasonToConnection.TryGetValue(warning, out var connectionId))
            {
                html = ArpaDependencyHtml.LinkPrepararViews(html, connectionId);
            }

            items.AppendLine($"<li>{html}</li>");
        }

        return $$"""
            <div class="message warnbox" style="padding: 14px 16px;">
              <div>&#9888; Configuracao incompleta detectada ({{warnings.Count}}) - corrija antes que a sincronizacao pare de funcionar:</div>
              <ul style="margin: 8px 0 0; padding-left: 20px; font-weight: 400;">
                {{items}}
              </ul>
            </div>
            """;
    }

    private static string BuildRejectedSalesHtml(IReadOnlyList<PdvRejectedSaleRecord> rejectedSales)
    {
        if (rejectedSales.Count == 0)
        {
            return string.Empty;
        }

        var rows = new StringBuilder();
        foreach (var sale in rejectedSales)
        {
            rows.AppendLine($"""
                <tr>
                  <td>{Html(sale.SaleNumber)}</td>
                  <td>{Html(sale.SaleId.ToString())}</td>
                  <td>{Html(sale.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture))}</td>
                  <td>{Html(sale.UpdatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"))}</td>
                  <td>{Html(string.IsNullOrWhiteSpace(sale.RejectionReason) ? "-" : sale.RejectionReason)}</td>
                  <td>
                    <form method="post" action="/pdv-sales/reprocess">
                      <input type="hidden" name="sale_id" value="{Html(sale.SaleId.ToString())}">
                      <button class="inline-button" type="submit">Reprocessar</button>
                    </form>
                  </td>
                </tr>
                """);
        }

        return $$"""
            <section class="card" style="margin-top: 12px;">
              <div class="label">Vendas PDV rejeitadas para reprocessamento</div>
              <table>
                <thead>
                  <tr><th>Venda</th><th>ID</th><th>Total</th><th>Atualizada em</th><th>Motivo</th><th>Acao</th></tr>
                </thead>
                <tbody>
                  {{rows}}
                </tbody>
              </table>
            </section>
            """;
    }

    private static void AppendPill(StringBuilder builder, string label, JsonNode? value)
    {
        var text = value is null || value.GetValueKind() == JsonValueKind.Null
            ? "-"
            : value.ToJsonString();

        builder.Append($"<span class=\"pill\">{Html(label)}: {Html(text.Trim('\"'))}</span>");
    }

    private static string ReadJsonString(JsonObject record, string key)
    {
        var value = record[key];
        if (value is null || value.GetValueKind() == JsonValueKind.Null)
        {
            return "-";
        }

        return value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : value.ToJsonString();
    }

    private static long ReadJsonLong(JsonNode node, string key)
    {
        var value = node.AsObject()[key];
        if (value is null || value.GetValueKind() == JsonValueKind.Null)
        {
            return 0;
        }

        try
        {
            return value.GetValueKind() == JsonValueKind.Number
                ? value.GetValue<long>()
                : 0;
        }
        catch (FormatException)
        {
            return 0;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private static string FormatOptionalDate(string value)
    {
        return DateTimeOffset.TryParse(value, out var parsed)
            ? parsed.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
            : value;
    }
}
