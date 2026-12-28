using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Common;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using McpServerEntity = nashira_backend.Data.Models.McpServer;
using Microsoft.AspNetCore.RateLimiting;

namespace nashira_backend.Controllers;

// Registered external MCP servers and their discovered tool catalogs.
//
// Registering a server means granting it the ability to run code on Nashira's
// behalf against whatever it is connected to, so writes are Admin-only. Reads are
// Viewer so the catalog is inspectable.
[ApiController]
[Route("api/mcp/servers")]
[Authorize(Policy = "Viewer")]
[EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
public class McpServerController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly ISecretProtector _protector;
    private readonly IMcpServerService _service;
    private readonly IAuditLogger _audit;

    public McpServerController(
        AppDbContext db, ICurrentUser user, ISecretProtector protector,
        IMcpServerService service, IAuditLogger audit)
    {
        _db = db;
        _user = user;
        _protector = protector;
        _service = service;
        _audit = audit;
    }

    [HttpGet]
    public async Task<ActionResult<ListResponse<McpServerResponse>>> Get(
        int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);
        // Someone else's owner-only hub server is not listed (legacy servers are listed as before).
        var q = _db.McpServers.AsNoTracking().Where(s => s.IsActive).VisibleTo(_user);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(s => s.Name).Skip(offset).Take(limit).ToListAsync(ct);
        var credentials = await CredentialRefsAsync(
            rows.Where(s => s.AuthCredentialId is not null).Select(s => s.AuthCredentialId!.Value), ct);

        return new OkObjectResult(new ListResponse<McpServerResponse>
        {
            Items = rows.Select(s => ToResponse(
                s, s.AuthCredentialId is { } cid ? credentials.GetValueOrDefault(cid) : null)).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<McpServerResponse>> GetById(Guid id, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var credentials = await CredentialRefsAsync(row.AuthCredentialId is { } cid ? [cid] : [], ct);
        return ToResponse(row, row.AuthCredentialId is { } id2 ? credentials.GetValueOrDefault(id2) : null);
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpPost]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpServerResponse>> Post([FromBody] CreateMcpServer dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Name)) throw new ValidationException("name is required");
        if (string.IsNullOrWhiteSpace(dto.Url)) throw new ValidationException("url is required");
        RequireAbsoluteHttpUrl(dto.Url);
        var authType = NormalizeAuthType(dto.AuthType);
        var connectionMode = NormalizeConnectionMode(dto.ConnectionMode);
        var protocolVersion = NormalizeProtocolVersion(connectionMode, dto.ProtocolVersion);
        RequireJsonObject(dto.Headers, "headers");

        CredentialRef? credential = null;
        if (dto.AuthCredentialId is { } credentialId)
            credential = await RequireCredentialAsync(credentialId, ct);

        var name = dto.Name.Trim();
        // Only a server the caller can see is a conflict: a name someone else holds privately is free (names
        // are unique per audience), so the answer never shows that such a server exists.
        if (await _db.McpServers.Where(s => s.Name == name && s.IsActive).VisibleTo(_user).AnyAsync(ct))
            throw new ConflictException("an MCP server with this name already exists", "mcp_server_name_taken");

        var now = DateTime.UtcNow;
        var row = new McpServerEntity
        {
            McpServerId = Guid.NewGuid(),
            Name = name,
            Description = dto.Description,
            Url = dto.Url.Trim(),
            Transport = McpServerEntity.TransportHttp,
            AuthType = authType,
            ConnectionMode = connectionMode,
            ProtocolVersion = protocolVersion,
            AuthConfigEncrypted = EncryptAuth(dto.AuthConfig),
            AuthCredentialId = dto.AuthCredentialId,
            HeadersJson = dto.Headers,
            TlsSkipVerify = dto.TlsSkipVerify ?? false,
            AllowPrivateNetwork = dto.AllowPrivateNetwork ?? false,
            TrustToolHints = dto.TrustToolHints ?? false,
            Enabled = dto.Enabled ?? true,
            Status = nashira_backend.Data.Models.Integration.StatusUnknown,
            CreatedBy = _user.IsAuthenticated ? _user.UserId : null,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.McpServers.Add(row);
        await SaveTranslatingNameCollisionAsync(row.Name, ct);

        await _audit.LogAsync("mcp_server", row.McpServerId, "create", after: Snapshot(row), ct: ct);

        return new CreatedAtActionResult(nameof(GetById), "McpServer", new { id = row.McpServerId }, ToResponse(row));
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpPut("{id:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpServerResponse>> Update(
        Guid id, [FromBody] UpdateMcpServer dto, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var before = Snapshot(row);
        var loadedConfig = row.AuthConfigEncrypted;
        var sensitiveBefore = (row.Url, row.AuthType, row.AuthCredentialId, row.AllowPrivateNetwork, row.TlsSkipVerify);

        if (dto.Name is not null && dto.Name.Trim().Length > 0)
        {
            var name = dto.Name.Trim();
            // Keeping its own name is never a conflict (the caller may see another server with that name).
            if (!string.Equals(name, row.Name, StringComparison.Ordinal)
                && await _db.McpServers.Where(s => s.Name == name && s.IsActive && s.McpServerId != id).VisibleTo(_user).AnyAsync(ct))
                throw new ConflictException("an MCP server with this name already exists", "mcp_server_name_taken");
            row.Name = name;
        }
        if (dto.Description is not null) row.Description = dto.Description;
        if (dto.Url is not null)
        {
            RequireAbsoluteHttpUrl(dto.Url);
            row.Url = dto.Url.Trim();
        }
        if (dto.AuthType is not null) row.AuthType = NormalizeAuthType(dto.AuthType);
        if (dto.ConnectionMode is not null || dto.ProtocolVersion is not null)
        {
            var mode = NormalizeConnectionMode(dto.ConnectionMode ?? row.ConnectionMode);
            // An absent protocol_version keeps the stored pin only while the server stays on
            // POST: switching to auto drops it instead of rejecting a request that never
            // mentioned a version. A version that is sent is always validated.
            var rawVersion = dto.ProtocolVersion
                ?? (mode == McpServerEntity.ModePost ? row.ProtocolVersion : null);
            row.ProtocolVersion = NormalizeProtocolVersion(mode, rawVersion);
            row.ConnectionMode = mode;
        }

        // Absent auth_config keeps the stored credentials: the API never returns them,
        // so the client cannot resubmit what it has, and treating "absent" as "clear"
        // would silently unauthenticate a server on every unrelated edit.
        // clear_auth_config wins over an auth_config sent with it: that auth_config is ignored, never
        // validated. EncryptAuth returns null for an absent value without validating anything.
        var clearConfig = dto.ClearAuthConfig == true;
        var submittedConfig = clearConfig ? null : dto.AuthConfig;
        var replaceConfig = clearConfig || submittedConfig is not null;
        var newConfig = EncryptAuth(submittedConfig);

        // Tri-state: Undefined (absent) leaves the link alone, null detaches, a guid relinks.
        switch (dto.AuthCredentialId.ValueKind)
        {
            case JsonValueKind.Undefined:
                break;
            case JsonValueKind.Null:
                row.AuthCredentialId = null;
                break;
            default:
                if (!dto.AuthCredentialId.TryGetGuid(out var credentialId))
                    throw new ValidationException("auth_credential_id must be a GUID or null");
                await RequireCredentialAsync(credentialId, ct);
                row.AuthCredentialId = credentialId;
                break;
        }

        if (dto.Headers is not null)
        {
            RequireJsonObject(dto.Headers, "headers");
            row.HeadersJson = dto.Headers;
        }
        if (dto.TlsSkipVerify is not null) row.TlsSkipVerify = dto.TlsSkipVerify.Value;
        if (dto.AllowPrivateNetwork is not null) row.AllowPrivateNetwork = dto.AllowPrivateNetwork.Value;
        if (dto.TrustToolHints is not null) row.TrustToolHints = dto.TrustToolHints.Value;
        if (dto.Enabled is not null) row.Enabled = dto.Enabled.Value;
        row.UpdatedAt = DateTime.UtcNow;

        // A pending OAuth authorization belongs to the configuration it was started for. A change to where
        // the server is, how it authenticates, which credential it uses or its network settings ends it: a
        // new attempt needs a fresh Authorize. (The callback also checks a binding hash of exactly these.)
        var sensitiveAfter = (row.Url, row.AuthType, row.AuthCredentialId, row.AllowPrivateNetwork, row.TlsSkipVerify);
        if (!replaceConfig && sensitiveAfter != sensitiveBefore && loadedConfig is not null)
        {
            var current = McpAuthConfigCodec.Decrypt(loadedConfig, _protector);
            if (current.HasPendingAuthorization)
            {
                current.ClearPendingAuthorization();
                replaceConfig = true;
                newConfig = McpAuthConfigCodec.Encrypt(current, _protector);
            }
        }

        // The encrypted config is replaced only over what this request read (McpAuthConfigWriter): a token
        // refresh or an OAuth callback that wrote it meanwhile is not silently undone. A conflict refuses
        // the whole update before anything else is saved. On a relational database that conditional swap is
        // its own statement, so it and the save of every other field run in one transaction: a save that
        // fails afterwards (a name taken meanwhile, 409) rolls the new credentials back too, instead of
        // leaving them stored against the previous URL.
        await using (var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null)
        {
            if (replaceConfig && !await McpAuthConfigWriter.ReplaceAsync(_db, row, loadedConfig, newConfig, null, ct))
                throw new ConflictException("the MCP server's authentication changed while this update was made; reload and try again",
                    "mcp_server_auth_changed");

            await SaveTranslatingNameCollisionAsync(row.Name, ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }

        // trust_tool_hints is the one to be able to point at afterwards: it decides
        // whether a remote server gets to tell us its tools are read-only, which in
        // turn decides whether calling them is confirmed with the user.
        await _audit.LogAsync("mcp_server", row.McpServerId, "update",
            before: before, after: Snapshot(row), ct: ct);

        return ToResponse(row);
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpDelete("{id:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpServerResponse>> Delete(Guid id, CancellationToken ct)
    {
        var row = await Find(id, ct);
        var before = Snapshot(row);
        row.IsActive = false;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync("mcp_server", row.McpServerId, "delete", before: before, ct: ct);

        return ToResponse(row);
    }

    // The endpoint and its trust settings. auth_config may hold material inline, so it
    // travels as a flag.
    private static object Snapshot(McpServerEntity m) => new
    {
        name = m.Name,
        url = m.Url,
        transport = m.Transport,
        auth_type = m.AuthType,
        connection_mode = m.ConnectionMode,
        protocol_version = m.ProtocolVersion,
        auth_credential_id = m.AuthCredentialId,
        tls_skip_verify = m.TlsSkipVerify,
        allow_private_network = m.AllowPrivateNetwork,
        trust_tool_hints = m.TrustToolHints,
        enabled = m.Enabled,
    };

    // Begin the OAuth authorization-code flow: returns the URL the browser must
    // visit to consent. The callback (McpOAuthCallbackController) completes it.
    // Ported from FlowWeaver's McpServerController.OAuthStart.
    [HttpPost("{id:guid}/oauth/start")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpOAuthStartResponse>> OAuthStart(
        Guid id, [FromServices] IMcpOAuthFlowService oauth, CancellationToken ct)
    {
        // Someone else's owner-only hub server is a missing one, before any flow starts.
        await Find(id, ct);
        var redirectUri = McpOAuthRedirect.CallbackUri(Request, id);
        // The pending authorization is bound to this admin: the callback completes it only while they
        // still exist, are active and are still an admin.
        var result = await oauth.StartAsync(id, _user.UserId, redirectUri, ct);
        if (result.Error is not null)
            throw new ValidationException(result.Error, result.ErrorCode ?? "validation_error");
        return new McpOAuthStartResponse { AuthorizationUrl = result.AuthorizationUrl! };
    }

    [HttpPost("{id:guid}/sync")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpSyncResponse>> Sync(Guid id, CancellationToken ct)
    {
        // Before any request goes out.
        await Find(id, ct);
        var r = await _service.SyncToolsAsync(id, ct);
        return new McpSyncResponse
        {
            Discovered = r.Discovered,
            Created = r.Created,
            Updated = r.Updated,
            Disappeared = r.Disappeared,
            Reappeared = r.Reappeared,
        };
    }

    [HttpPost("{id:guid}/check")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Operator")]
    [SkipAudit] // diagnostic, not a configuration mutation
    public async Task<ActionResult<McpHealthResponse>> Check(Guid id, CancellationToken ct)
    {
        // Before any request goes out or any status changes.
        await Find(id, ct);
        var r = await _service.CheckAsync(id, ct);
        return new McpHealthResponse
        {
            Status = r.Status, ElapsedMs = r.ElapsedMs, Error = r.Error, ToolCount = r.ToolCount, ErrorCode = r.ErrorCode,
        };
    }

    [HttpGet("{id:guid}/tools")]
    public async Task<ActionResult<ListResponse<McpToolResponse>>> Tools(
        Guid id, bool includeRetired = false, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);
        await Find(id, ct);

        var q = _db.McpTools.AsNoTracking().Where(t => t.McpServerId == id && t.IsActive);
        if (!includeRetired) q = q.Where(t => t.DisappearedAt == null);

        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(t => t.Name).Skip(offset).Take(limit).ToListAsync(ct);
        return new OkObjectResult(new ListResponse<McpToolResponse>
        {
            Items = rows.Select(ToToolResponse).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        });
    }

    [HttpPut("{id:guid}/tools/{toolId:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Admin")]
    public async Task<ActionResult<McpToolResponse>> UpdateTool(
        Guid id, Guid toolId, [FromBody] UpdateMcpTool dto, CancellationToken ct)
    {
        await Find(id, ct);
        var row = await _db.McpTools.FirstOrDefaultAsync(
            t => t.McpToolId == toolId && t.McpServerId == id && t.IsActive, ct);
        if (row is null) throw new NotFoundException("mcp tool not found");

        if (dto.Enabled is not null) row.Enabled = dto.Enabled.Value;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return ToToolResponse(row);
    }

    // Manual invocation, for verifying a server works before a workflow depends on
    // it. Operator: it executes against a live external system.
    //
    // CallAsync leaves transport failures and refusals to its callers (the AI and workflow
    // callers classify them themselves), so this endpoint classifies them too. A refusal by
    // the egress policy, a refused redirect and a failure whose exception graph could not be
    // searched in full are final 400s with fixed text and their code; the transport exception
    // around them names host:port, so neither it nor its message is logged or returned. Left
    // unhandled they would reach the last-resort handler, which logs the whole exception.
    [HttpPost("{id:guid}/call")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    [Authorize(Policy = "Operator")]
    public async Task<ActionResult<McpCallResponse>> Call(
        Guid id, [FromBody] McpCallRequest req,
        [FromServices] ILogger<McpServerController> logger, [FromServices] IToolCallGate gate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Tool)) throw new ValidationException("tool is required");
        var args = req.Arguments ?? EmptyArgs;
        if (args.ValueKind != JsonValueKind.Object)
            throw new ValidationException("arguments must be a JSON object");
        if (!ArgumentText.Readable(args))
            throw new ValidationException("arguments contain text that cannot be read, or are nested too deeply");

        // A hub server's tools go through the gate first, before anything reads a secret. Only read
        // tools can be called here: this endpoint has no exact-call approval, so a write or
        // destructive tool of a hub server is refused (until the hub's own try-a-tool exists).
        // Its id, name and ownership columns only: the gate needs nothing else, and the call goes by id.
        var server = await ConnectionVisibilityFilters.McpServerHeadAsync(_db, id, ct);
        HubToolCall? gated = null;
        if (server is not null && await gate.ResolveMcpAsync(server, req.Tool.Trim(), args, ct) is { } hubCall)
        {
            // Someone else's owner-only server is a missing one, before the role or anything else is
            // looked at (the gate records the refusal).
            if (server.HiddenFrom(_user))
            {
                await gate.EvaluateAsync(hubCall, ToolCallSurface.Manual, ct);
                throw new NotFoundException("mcp server not found");
            }
            var decision = await gate.EvaluateAsync(hubCall, ToolCallSurface.Manual, ct);
            if (!decision.Allowed)
                throw decision.RefusalCode switch
                {
                    // Someone else's owner-only server answers exactly as one that does not exist.
                    ToolCallRefusal.NotFound => new NotFoundException("mcp server not found"),
                    ToolCallRefusal.RoleDenied or ToolCallRefusal.ResourceDenied or ToolCallRefusal.NotGranted
                        or ToolCallRefusal.ManualWriteRefused => new ForbiddenException(decision.Message, decision.RefusalCode!),
                    _ => new ValidationException(decision.Message, decision.RefusalCode!),
                };
            // Runs exactly the canonical arguments the gate checked.
            args = decision.CanonicalArgs!.Value;
            gated = hubCall;
        }

        McpCallResult result;
        try
        {
            // A hub server runs only while it is still the one the gate allowed (same id and name, live, one the
            // caller may see), decided in the query that loads it; otherwise it is a missing server, as an
            // unknown id is (nothing of it is read). A legacy server runs as before.
            result = gated is null
                ? await _service.CallAsync(id, req.Tool.Trim(), args, ct)
                : await _service.CallGatedAsync(new McpCallScope(id, server!.Name, _user), req.Tool.Trim(), args, ct)
                  ?? throw new NotFoundException("mcp server not found");
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not a refusal.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.FindIncludingRedirectSearch(ex) is { } refused)
        {
            // Includes a failure whose graph could not be searched in full (inspection_incomplete).
            logger.LogWarning("mcp.call.egress_refused server={Server} reason={Reason}", id, refused.Reason);
            throw new ValidationException(refused.PublicMessage, EgressRefusedException.Code);
        }
        catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect)
        {
            // Includes a redirect whose target check ran out of time (target_not_checked).
            logger.LogWarning("mcp.call.redirect_refused server={Server} status={Status} reason={Reason}",
                id, redirect.StatusCode, redirect.Reason);
            throw new ValidationException(McpServerService.RedirectText(redirect), RedirectRefusedException.Code);
        }

        if (gated is null)
            return new McpCallResponse
            {
                Content = result.Content, Structured = result.Structured, IsError = result.IsError,
            };

        // A hub server's result is screened, text and structured, before anyone sees it: the same screening as
        // the chat and workflow results (and withheld where those would withhold it).
        var screened = await gate.ScreenResultAsync(gated,
            JsonSerializer.SerializeToElement(new { content = result.Content, structured = result.Structured }), ct);
        if (screened.Outcome == ScreenOutcome.Withheld)
            return new McpCallResponse { Content = screened.Result.GetRawText(), Structured = null, IsError = true };
        var structured = screened.Result.TryGetProperty("structured", out var s) && s.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? s.Clone() : (JsonElement?)null;
        return new McpCallResponse
        {
            Content = screened.Result.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : string.Empty,
            Structured = structured,
            IsError = result.IsError,
        };
    }

    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement;

    private byte[]? EncryptAuth(JsonElement? authConfig)
    {
        if (authConfig is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind != JsonValueKind.Object)
            throw new ValidationException("auth_config must be a JSON object");

        McpAuthConfig? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<McpAuthConfig>(el.GetRawText());
        }
        catch (JsonException)
        {
            throw new ValidationException("auth_config does not match the expected shape");
        }
        // The pending-authorization fields, the authorization generation and the claim are written only by the
        // authorize flow; a client cannot plant a verifier, a nonce, an initiator, a generation or a claim.
        parsed?.ClearPendingAuthorization();
        if (parsed is not null)
        {
            parsed.AuthorizationGeneration = null;
            parsed.AuthorizationClaim = null;
        }
        return McpAuthConfigCodec.Encrypt(parsed, _protector);
    }

    private sealed record CredentialRef(string Name, string AuthMethod);

    // Same rule as Integration: the credential must exist, be active, and carry
    // material an HTTP request can actually send. An SSH key cannot.
    private async Task<CredentialRef> RequireCredentialAsync(Guid id, CancellationToken ct)
    {
        var row = await _db.Credentials.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CredentialId == id && c.IsActive, ct);
        if (row is null) throw new ValidationException("auth_credential_id not found");

        if (!McpCredentialAuth.IsHttpUsable(row.AuthMethod))
            throw new ValidationException(
                $"credential '{row.Name}' has auth_method '{row.AuthMethod}', which cannot authenticate " +
                "an HTTP request; use password, token, api_key or oauth2");

        return new CredentialRef(row.Name, row.AuthMethod);
    }

    private async Task<Dictionary<Guid, CredentialRef>> CredentialRefsAsync(
        IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0) return [];

        return await _db.Credentials.AsNoTracking()
            .Where(c => wanted.Contains(c.CredentialId))
            .ToDictionaryAsync(c => c.CredentialId, c => new CredentialRef(c.Name, c.AuthMethod), ct);
    }

    private static string NormalizeAuthType(string? raw)
    {
        var v = (raw ?? McpServerEntity.AuthNone).Trim().ToLowerInvariant();
        if (!McpServerEntity.AuthTypes.Contains(v))
            throw new ValidationException($"auth_type must be one of: {string.Join(", ", McpServerEntity.AuthTypes)}");
        return v;
    }

    private static void RequireAbsoluteHttpUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ValidationException("url must be an absolute http(s) URL");
    }

    // Absent or blank means auto, the original behaviour.
    internal static string NormalizeConnectionMode(string? rawMode)
    {
        var mode = string.IsNullOrWhiteSpace(rawMode)
            ? McpServerEntity.ModeAuto : rawMode.Trim().ToLowerInvariant();
        if (!McpServerEntity.ConnectionModes.Contains(mode))
            throw new ValidationException(
                $"connection_mode must be one of: {string.Join(", ", McpServerEntity.ConnectionModes)}");
        return mode;
    }

    // A pinned protocol version only applies to POST. Blank means "no pin" in any mode;
    // anything else is validated and, with auto, refused rather than silently dropped, so
    // a caller never believes it pinned a version that was thrown away.
    internal static string? NormalizeProtocolVersion(string mode, string? rawVersion)
    {
        var version = string.IsNullOrWhiteSpace(rawVersion) ? null : rawVersion.Trim();
        if (version is null) return null;

        if (version == McpServerEntity.ProtocolVersionHttpSse)
            throw new ValidationException(
                $"protocol_version {version} predates Streamable HTTP and cannot be pinned; " +
                "use connection_mode \"auto\" for HTTP+SSE servers");
        if (!McpServerEntity.ProtocolVersions.Contains(version))
            throw new ValidationException(
                $"protocol_version must be empty or one of: {string.Join(", ", McpServerEntity.ProtocolVersions)}");
        if (mode != McpServerEntity.ModePost)
            throw new ValidationException(
                "protocol_version can only be pinned with connection_mode \"post\"; send it empty for \"auto\"");
        return version;
    }

    private static void RequireJsonObject(string? json, string field)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ValidationException($"{field} must be a JSON object");
        }
        catch (JsonException)
        {
            throw new ValidationException($"{field} is not valid JSON");
        }
    }

    // A save that loses a race on the per-audience name index answers 409 with the caller's own name, as
    // integrations do. Only 23505 on an index of this table is translated: anything else is another fault.
    // The other row is always one the caller may see (a hidden one is in another index), so its existence
    // was already known; nothing about it is said.
    private async Task SaveTranslatingNameCollisionAsync(string name, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" } pg
                  && pg.ConstraintName?.StartsWith("IX_mcp_servers_", StringComparison.Ordinal) == true)
        {
            throw new ConflictException($"an MCP server named '{name}' already exists", "mcp_server_name_taken");
        }
    }

    // Every route by id: someone else's owner-only hub server is a missing one, before anything is read,
    // changed or called.
    private async Task<McpServerEntity> Find(Guid id, CancellationToken ct)
    {
        // Whose first (ownership columns only); the row, configuration included, is loaded only once the
        // caller may reach it.
        if (!await _db.McpServers.AnyAsync(s => s.McpServerId == id && s.IsActive, ct)
            || await _db.McpServerHiddenFromAsync(id, _user, ct))
            throw new NotFoundException("mcp server not found");
        var row = await _db.McpServers.FirstOrDefaultAsync(s => s.McpServerId == id && s.IsActive, ct);
        if (row is null || row.HiddenFrom(_user)) throw new NotFoundException("mcp server not found");
        return row;
    }

    private static McpServerResponse ToResponse(McpServerEntity s, CredentialRef? credential = null) => new()
    {
        McpServerId = s.McpServerId,
        Name = s.Name,
        Description = s.Description,
        Url = s.Url,
        Transport = s.Transport,
        AuthType = s.AuthType,
        ConnectionMode = s.ConnectionMode,
        ProtocolVersion = s.ProtocolVersion,
        HasCredentials = s.AuthConfigEncrypted is { Length: > 0 } || s.AuthCredentialId is not null,
        AuthCredentialId = s.AuthCredentialId,
        AuthCredentialName = credential?.Name,
        TlsSkipVerify = s.TlsSkipVerify,
        AllowPrivateNetwork = s.AllowPrivateNetwork,
        TrustToolHints = s.TrustToolHints,
        Status = s.Status,
        LastCheckError = s.LastCheckError,
        LastCheckedAt = s.LastCheckedAt,
        ToolsSyncedAt = s.ToolsSyncedAt,
        ToolCount = s.ToolCount,
        Enabled = s.Enabled,
        IsActive = s.IsActive,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt,
    };

    private static McpToolResponse ToToolResponse(nashira_backend.Data.Models.McpTool t) => new()
    {
        McpToolId = t.McpToolId,
        McpServerId = t.McpServerId,
        Name = t.Name,
        Title = t.Title,
        Description = t.Description,
        InputSchema = ParseSchema(t.InputSchemaJson),
        ReadOnlyHint = t.ReadOnlyHint,
        DisappearedAt = t.DisappearedAt,
        Enabled = t.Enabled,
        UpdatedAt = t.UpdatedAt,
    };

    private static JsonElement ParseSchema(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return EmptyArgs;
        }
    }
}
