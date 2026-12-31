using System.Reflection;
using System.Text;
using LeagueTracker.Api.Accounts;
using LeagueTracker.Api.Auth;
using LeagueTracker.Api.Data;
using LeagueTracker.Api.Registry;
using LeagueTracker.Api.Riot;
using LeagueTracker.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Match = LeagueTracker.Api.Data.Match;

var builder = WebApplication.CreateBuilder(args);
const string PublicReadCache = "public-read";

builder.Services.AddWindowsService(o => o.ServiceName = "LeagueTracker");
builder.Services.Configure<RiotOptions>(builder.Configuration.GetSection("Riot"));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.Configure<AccountsOptions>(builder.Configuration.GetSection("Accounts"));
builder.Services.Configure<AgentsOptions>(builder.Configuration.GetSection("Agents"));
builder.Services.Configure<ProxyOptions>(builder.Configuration.GetSection("Proxy"));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));
builder.Services.Configure<UploadsOptions>(builder.Configuration.GetSection("Uploads"));

// One PostgreSQL database: the registry (users, the accounts they own, the
// machines they enrolled) in its own schema, every tracked account in its own.
builder.Services.AddSingleton<DatabaseServer>();
builder.Services.AddSingleton<RegistryDatabase>();
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<RegistryBootstrap>();
builder.Services.AddSingleton<ClaimService>();

// One process, many tracked accounts: each request/job is bound to one
// (AccountContext) and everything account-shaped - data folder, schema,
// Riot routing, live game, running job, render leases - resolves through it.
builder.Services.AddSingleton<AccountRegistry>();
builder.Services.AddScoped<AccountContext>();
builder.Services.AddSingleton<AccountScopes>();
builder.Services.AddSingleton<AccountInitializer>();
builder.Services.AddDbContext<LeagueDbContext>((sp, o) =>
    sp.GetRequiredService<DatabaseServer>().Configure(o, DatabaseServer.AccountSchema(sp.GetRequiredService<AccountContext>().Current)));

builder.Services.AddSingleton<RiotRateLimiter>();
builder.Services.AddSingleton<IRiotKeyProvider, RiotKeyProvider>();
builder.Services.AddSingleton<RankCache>();
builder.Services.AddPerAccount<JobStatusService>();
builder.Services.AddTransient<RiotRateLimitHandler>();
// Generous timeout: the rate limiter paces requests INSIDE the handler, so a
// burst legitimately waits out the key's 2-minute budget before sending.
builder.Services.AddHttpClient<RiotApiClient>(c => c.Timeout = TimeSpan.FromMinutes(10))
    .AddHttpMessageHandler<RiotRateLimitHandler>();

builder.Services.AddScoped<DataPaths>();
builder.Services.AddScoped<RankLookupService>();
builder.Services.AddScoped<LpService>();
builder.Services.AddScoped<MatchIngestService>();
builder.Services.AddScoped<TrackedPlayerService>();
builder.Services.AddScoped<HistorySyncService>();
builder.Services.AddScoped<ImportService>();
builder.Services.AddScoped<AnalyticsReprocessService>();
builder.Services.AddScoped<ChallengesBenchmarkService>();
builder.Services.AddScoped<ReplayArchiveService>();
builder.Services.AddScoped<ClipService>();
builder.Services.AddScoped<FullGameService>();
builder.Services.AddScoped<HighlightsService>();
builder.Services.AddScoped<TimelineSeriesService>();
builder.Services.AddScoped<MatchTrackService>();
builder.Services.AddScoped<LensService>();
builder.Services.AddScoped<FundamentalsService>();
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<ReviewReelService>();
builder.Services.AddScoped<GameplanService>();
builder.Services.AddPerAccount<RenderLeaseService>();
builder.Services.AddSingleton<RenderPendingCount>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<AgentKeyStore>();
builder.Services.AddHttpClient("github", c =>
{
    c.Timeout = TimeSpan.FromMinutes(10);   // a 130 MB asset on a slow day
    c.DefaultRequestHeaders.UserAgent.ParseAdd("LeagueTracker/1.0 (+https://github.com/r-alvarez/LeagueTracker)");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});
builder.Services.AddHostedService<AgentReleaseSyncService>();
// Invites: singleton so the management token is obtained once per expiry,
// with factory-made clients underneath so handlers still rotate.
builder.Services.AddHttpClient(Auth0ManagementClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<Auth0ManagementClient>();
builder.Services.AddScoped<VodService>();
builder.Services.Configure<SiteOptions>(builder.Configuration.GetSection("Site"));
builder.Services.AddHttpClient(nameof(YouTubeChapterService), client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<YouTubeChapterService>();
builder.Services.AddSingleton<YouTubeChapterSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<YouTubeChapterSweeper>());
builder.Services.AddScoped<UploadQuota>();
builder.Services.AddHostedService<TempFileSweeper>();
builder.Services.Configure<MediaRetentionOptions>(builder.Configuration.GetSection("Retention"));
builder.Services.AddHttpClient(PatchReference.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<PatchReference>();
builder.Services.AddScoped<MediaRetentionService>();
builder.Services.AddPerAccount<LiveGameState>();
builder.Services.AddSingleton<PollerHeartbeat>();
builder.Services.AddHostedService<MatchPollerService>();

// Vite dev server origin - Development only: with a session cookie in play a
// standing cross-origin allowance would be a CSRF/exfiltration path.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
        p.WithOrigins("http://localhost:5173").AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
}

builder.AddTrackerAuth();

// Session cookies are encrypted with Data Protection keys. Left at the
// default those keys live in the container's filesystem, so every redeploy
// invented new ones and signed everyone out - and an OIDC login in flight
// across a restart failed on a nonce it could no longer read. Keys go beside
// the data instead. They are unencrypted at rest (no DPAPI on Linux, no
// certificate here): that folder is as sensitive as a session cookie.
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(DataProtectionKeyDir(builder)))
    .SetApplicationName("LeagueTracker");

// Tracking a Riot ID costs a Riot call, a folder, a database and a permanent
// poller slot: a signed-in person gets a handful per hour, not a script's worth.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Once reads are public, a script with no credentials must not be able to
    // saturate the NAS (audit D7).
    o.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(RateLimitPolicies.GlobalPartition);
    o.AddPolicy("account-add", http => System.Threading.RateLimiting.RateLimitPartition.GetSlidingWindowLimiter(
        http.User.FindFirst(TrackerClaims.UserId)?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new System.Threading.RateLimiting.SlidingWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromHours(1), SegmentsPerWindow = 4, QueueLimit = 0 }));
    // Each invite is a user created at Auth0 and a mail sent in our name: an
    // admin's hand, not a loop's - and a stolen admin session gets 20, not
    // the tenant's MAU quota.
    o.AddPolicy("invite", http => System.Threading.RateLimiting.RateLimitPartition.GetSlidingWindowLimiter(
        http.User.FindFirst(TrackerClaims.UserId)?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new System.Threading.RateLimiting.SlidingWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromHours(1), SegmentsPerWindow = 4, QueueLimit = 0 }));
    o.AddClaimRateLimits();
});

// Behind Traefik (and Cloudflare in front of it) the socket peer is always the
// proxy: without this every agent enrolment shared one "IP", the per-IP
// pending cap locked everyone out after three, and the Data page's LastIp -
// the owner's one clue that a pending machine is really a friend's - was the
// proxy's address. Nothing reaches the container except through the proxy
// (no host ports on the NAS), so every hop is trusted; Cloudflare's own
// header carries the client past the edge.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// The heavy public reads (a match with four includes, the lens, the
// fundamentals) are identical for every anonymous visitor within a short
// window; a signed-in owner's requests are never cached, so their own edits
// show at once.
builder.Services.AddOutputCache(o => o.AddPolicy(PublicReadCache, p => p.Expire(TimeSpan.FromSeconds(30)).SetVaryByQuery("*")));

// Compress JSON app-side: the Traefik deployment doesn't compress (the old
// Caddy proxy did), and this way every proxy setup gets it for free.
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);

var app = builder.Build();

// Every account gets its db created/upgraded now; one that fails is marked
// unavailable (503 on its API, skipped by the poller, retried every minute)
// instead of taking the process down.
var initializer = app.Services.GetRequiredService<AccountInitializer>();
foreach (var account in app.Services.GetRequiredService<AccountRegistry>().All) initializer.EnsureReady(account);
app.Services.GetRequiredService<RegistryBootstrap>().Run();
// Built now, not on the first agent request: its one-time agents.json import
// belongs in the boot log next to the account import.
var agentKeys = app.Services.GetRequiredService<AgentKeyStore>();
foreach (var orphan in app.Services.GetRequiredService<AgentRegistry>().OverridesForUnknownKeys(agentKeys))
{
    app.Logger.LogWarning("Agent__Profiles__{Name}__* matches no enrolled key - overrides are keyed by the key id shown on the Machines page, not by a machine's name", orphan);
}

// Whether invites can reach Auth0, said once at boot. Without this the only
// symptom of a missing stack variable is a sentence on the People page after
// someone has already been added.
{
    var auth = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
    List<string> missing = [];
    if (!auth.Oidc.Configured) missing.Add("Auth__Oidc__*");
    if (auth.Management.ClientId is not { Length: > 0 }) missing.Add("Auth__Management__ClientId");
    if (auth.Management.ClientSecret is not { Length: > 0 }) missing.Add("Auth__Management__ClientSecret");
    if (missing is { Count: 0 })
        app.Logger.LogInformation("Auth0 management configured: invites create the sign-in and Auth0 mails it (connection {Connection})", auth.Management.Connection);
    else
        app.Logger.LogWarning("Auth0 management not configured ({Missing}) - invites will create the person here only", string.Join(", ", missing));
}

app.UseForwardedHeaders();
{
    var trusted = ClientAddress.ParseNetworks(app.Services.GetRequiredService<IOptions<ProxyOptions>>().Value.ClientIpHeaderFrom);
    var ignoredOnce = 0;
    app.Use((http, next) =>
    {
        if (http.Request.Headers.TryGetValue(ClientAddress.CloudflareHeader, out var header))
        {
            if (ClientAddress.FromHeader(http.Connection.RemoteIpAddress, header.FirstOrDefault(), trusted) is { } client)
                http.Connection.RemoteIpAddress = client;
            // Said once: if the proxy in front does not hand us Cloudflare's
            // edge address, every enrolment shares the proxy's and the per-IP
            // cap locks friends out after three - the bug D-H6 fixed.
            else if (Interlocked.Exchange(ref ignoredOnce, 1) is 0)
                app.Logger.LogWarning("{Header} from peer {Peer} ignored - not in Proxy:ClientIpHeaderFrom (Cloudflare's ranges by default)", ClientAddress.CloudflareHeader, http.Connection.RemoteIpAddress);
        }
        return next(http);
    });
}
app.UseRouting();
if (app.Environment.IsDevelopment()) app.UseCors();
// Binding needs the route values (after routing) and must precede
// authorization (the Owner/Agent policies judge against the bound account).
app.UseMiddleware<AccountBindingMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseCsrfGuard();
app.UseOutputCache();
app.UseResponseCompression();
// Hashed bundles never change; everything else (index.html above all) must
// revalidate every load - without an explicit Cache-Control, browsers apply
// heuristic freshness and keep serving a pre-deploy bundle for days.
var staticFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        ctx.Context.Request.Path.StartsWithSegments("/assets")
            ? "public,max-age=31536000,immutable"
            : "no-cache",
};
app.UseDefaultFiles();
app.UseStaticFiles(staticFiles);

// One mount for humans and machines: /api/a/{region}/{slug}/... - the SPA
// names the account, an agent names it on its key. The binding middleware
// has chosen the account by the time a handler runs; a slug from before a
// rename redirects there.
MapAccountApi(app.MapGroup("/api/a/{region:regex(^[a-z]{{2,4}}$)}/{slug}"));

// An account whose db could not be opened answers 503 with the reason on
// every account-scoped route (this also retries the initialisation once a
// minute, so a transient lock clears itself); the global routes - the
// account list, agent enrolment, releases - keep working regardless.
static async ValueTask<object?> RequireAvailableAccount(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
{
    var account = context.HttpContext.RequestServices.GetRequiredService<AccountContext>().Current;
    var initializer = context.HttpContext.RequestServices.GetRequiredService<AccountInitializer>();
    return initializer.EnsureReady(account)
        ? await next(context)
        : Results.Problem($"{account.RiotId} is unavailable: {initializer.ErrorFor(account)}", statusCode: 503, title: "Account unavailable");
}

// The declared length is the client's word (and a chunked body declares
// none), so the budget is enforced on the bytes as they arrive.
// Ranked replays run 10-30 MB; anything far past that is not a replay.
const long MaxReplayBytes = 128L * 1024 * 1024;

static async Task<IResult> StoreUploadAsync(HttpRequest request, string target, UploadQuota quota, long cap, CancellationToken ct)
{
    using var reservation = quota.Reserve(request.ContentLength, cap);
    if (reservation.Refusal is { } refused) return Refuse(refused);
    request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = cap;

    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    var temp = target + ".tmp";
    await using (var file = File.Create(temp))
    {
        if (!await UploadQuota.CopyWithinAsync(request.Body, file, reservation.Budget, ct))
        {
            file.Close();
            File.Delete(temp);
            return Refuse(reservation.Exceeded);
        }
    }
    File.Move(temp, target, overwrite: true);
    return Results.Ok(new { bytes = new FileInfo(target).Length });
}

// A video past Cloudflare's ~100MB body limit arrives as ordered pieces in
// {target}.part, then a commit that checks the assembled size.
static async Task<IResult> AppendChunkAsync(HttpRequest request, string part, long offset, UploadQuota quota, long maxBytes, CancellationToken ct)
{
    if (offset < 0 || offset >= maxBytes) return Refuse(UploadRefusal.TooLarge);
    // The assembled file, not the chunk, is what the cap bounds: appends at
    // offset <= length were otherwise open-ended.
    using var reservation = quota.Reserve(request.ContentLength, maxBytes - offset);
    if (reservation.Refusal is { } refused) return Refuse(refused);

    request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!
        .MaxRequestBodySize = 256L * 1024 * 1024;

    Directory.CreateDirectory(Path.GetDirectoryName(part)!);
    await using var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    if (offset > file.Length) return Results.Conflict(new { expected = file.Length });
    // Starting over: a re-render is a different file, and the tail of a longer
    // abandoned one would fail the size check at commit.
    if (offset == 0) file.SetLength(0);
    file.Seek(offset, SeekOrigin.Begin);
    if (!await UploadQuota.CopyWithinAsync(request.Body, file, reservation.Budget, ct))
    {
        file.SetLength(0);
        return Refuse(reservation.Exceeded);
    }
    return Results.Ok(new { length = file.Length });
}

static IResult CommitChunks(string? target, long size)
{
    if (target is null || !File.Exists(target + ".part")) return Results.NotFound();
    var part = target + ".part";
    if (new FileInfo(part).Length != size)
    {
        File.Delete(part); // wrong size = a chunk went missing; restart clean
        return Results.Conflict(new { error = "assembled size mismatch - upload restarted" });
    }
    File.Move(part, target, overwrite: true);
    return Results.Ok();
}

static IResult Refuse(UploadRefusal refusal) => Results.Json(
    new { error = UploadQuota.Describe(refusal) },
    statusCode: refusal is UploadRefusal.TooLarge ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status507InsufficientStorage);

// The public shape of an account: no rename history (names a player left
// behind), no owner id unless an admin asks (links a main to a smurf), no
// database error text (audit A6).
AccountView ViewOf(Account a, Caller caller) => new(
    a.Id, a.Slug, a.Label, a.RiotId, a.GameName, a.TagLine, a.HideLp, a.Platform,
    a.RegionCode, a.UrlPath, a.FromConfig,
    a.IsOwned, caller.IsUser && a.OwnerUserId == caller.UserId, a.MediaPublic,
    initializer.IsReady(a),
    caller.IsAdmin ? a.OwnerUserId : null);

// Read data, so a visitor gets it only once PublicReads is on; the SPA shows
// the sign-in screen on a 401. Any other account is reached by name through
// /resolve, never by listing the population.
app.MapGet("/api/accounts", (AccountRegistry registry, AccountContext acct, Caller caller) => Results.Ok(new
{
    Default = registry.Default.Slug,
    // The account this request is bound to (the default, since the global
    // routes name none) - the SPA lands there when the URL has no slug.
    Current = acct.Slug,
    registry.CanAdd,
    Regions = Platforms.All.Select(p => new { Code = p.Code, p.Label, p.Platform }),
    Accounts = (caller.IsAdmin ? registry.All : caller.UserId is { } user ? registry.OwnedBy(user) : []).Select(a => ViewOf(a, caller)),
})).RequireAuthorization(Policies.Read);

// What a URL names: the current slug or one from before a rename, in the
// region given (a bare /{slug} from the one-site build gives none). A slug
// that exists in another region is a suggestion, not a match.
app.MapGet("/api/accounts/resolve", (string slug, string? region, AccountRegistry registry, Caller caller) =>
{
    var found = registry.BySlug(slug) ?? registry.ByPreviousSlug(slug);
    if (found is null) return Results.NotFound(new { error = $"No account named {slug}", suggestion = (AccountView?)null });
    if (region is { Length: > 0 } && !found.RegionCode.Equals(region, StringComparison.OrdinalIgnoreCase))
        return Results.NotFound(new { error = $"No account named {slug} in {region}", suggestion = ViewOf(found, caller) });
    return Results.Ok(new { account = ViewOf(found, caller), canonical = "/" + found.UrlPath });
}).RequireAuthorization(Policies.Read);

// The "add account" box: a Riot ID typed by a person, checked against Riot
// (account-v1 answers with the canonical casing and the puuid), then given a
// folder, a database and a place in the poller's round - no redeploy.
app.MapPost("/api/accounts", async (AddAccountRequest request, Caller caller, AccountRegistry registry, AccountScopes scopes, AccountInitializer initializer, IRiotKeyProvider keys, CancellationToken ct) =>
{
    if (!registry.CanAdd) return Results.Problem("This deployment takes accounts from configuration only (Accounts:DataRoot is not set)", statusCode: 409);
    // Checked before the Riot call as well as inside Add: a full tracker
    // should not spend key budget confirming a Riot ID it will refuse.
    if (registry.AtCapacity) return Results.Problem("This tracker is full - no more accounts can be added right now", statusCode: 409);
    if (registry.AtCapacityFor(caller.UserId!)) return Results.Problem("You already track the most accounts allowed here - untrack one to add another", statusCode: 409);
    var (gameName, tagLine) = ParseRiotId(request.RiotId);
    if (gameName is null || tagLine is null) return Results.BadRequest(new { error = "Type the Riot ID as GameName#TAG" });
    var platform = Platforms.ByCode(request.Region) ?? Platforms.ByPlatform(request.Region);
    if (platform is null) return Results.BadRequest(new { error = $"Unknown region '{request.Region}'" });
    if (registry.BySlug($"{gameName}-{tagLine}") is { } existing) return Results.Conflict(new { error = $"{existing.RiotId} is already tracked", account = ViewOf(existing, caller) });
    if (keys.GetKey() is null) return Results.Problem("No Riot API key configured - the account cannot be verified", statusCode: 503);

    // Resolve through a scope bound to a throwaway account with the target
    // routing: account-v1 is regional, and the typed casing may be off.
    var probe = new Account { GameName = gameName, TagLine = tagLine, Platform = platform.Platform, Region = platform.Region, DataDir = Path.GetTempPath() };
    AccountDto resolved;
    using (var scope = scopes.Create(probe))
    {
        try
        {
            resolved = await scope.ServiceProvider.GetRequiredService<RiotApiClient>().GetAccountAsync(gameName, tagLine, ct);
        }
        catch (RiotApiException ex) when (ex.StatusCode == 404)
        {
            return Results.NotFound(new { error = $"Riot knows no account {gameName}#{tagLine} in {platform.Label}" });
        }
        catch (RiotApiException ex)
        {
            return Results.Problem($"Riot answered {ex.StatusCode} while checking the account{(ex.IsAuthFailure ? " - the API key is invalid or expired" : "")}", statusCode: 502);
        }
    }
    if (registry.ByPuuid(resolved.Puuid) is { } samePlayer) return Results.Conflict(new { error = $"{samePlayer.RiotId} is already tracked (same player, renamed)", account = ViewOf(samePlayer, caller) });
    Account account;
    try
    {
        account = registry.Add(resolved.GameName ?? gameName, resolved.TagLine ?? tagLine, platform.Platform, request.DisplayName, resolved.Puuid, caller.UserId);
    }
    catch (InvalidOperationException ex) when (ex is AccountConflictException or AccountQuotaException)
    {
        return Results.Conflict(new { error = ex.Message });
    }
    if (!initializer.EnsureReady(account))
    {
        return Results.Problem($"{account.RiotId} is registered but its database could not be initialised: {initializer.ErrorFor(account)}", statusCode: 503);
    }
    using (var scope = scopes.Create(account))
    {
        await scope.ServiceProvider.GetRequiredService<TrackedPlayerService>().StorePuuidAsync(resolved.Puuid, ct);
    }
    return Results.Created($"/{account.UrlPath}/", ViewOf(account, caller));
}).RequireAuthorization(Policies.User).RequireRateLimiting("account-add");

// Untrack (the folder stays on the NAS). Configured accounts say no; so
// does anyone but the owner, an admin, or the adder of an unclaimed one.
app.MapDelete("/api/accounts/{idOrSlug}", (string idOrSlug, Caller caller, AccountRegistry registry, AccountInitializer initializer) =>
{
    var decoded = Uri.UnescapeDataString(idOrSlug);
    if ((registry.ById(decoded) ?? registry.BySlug(decoded)) is not { } account) return Results.NotFound();
    if (!registry.MayUntrack(account, caller.UserId, caller.IsAdmin)) return Results.Forbid();
    if (!registry.Remove(account.Id)) return Results.Conflict(new { error = "configured accounts are removed from the compose, not here" });
    initializer.Forget(account.Id);
    return Results.NoContent();
}).RequireAuthorization(Policies.User);

static (string? GameName, string? TagLine) ParseRiotId(string? riotId)
{
    if (riotId is not { Length: > 0 }) return (null, null);
    var hash = riotId.LastIndexOf('#');
    if (hash <= 0 || hash == riotId.Length - 1) return (null, null);
    var name = riotId[..hash].Trim();
    var tag = riotId[(hash + 1)..].Trim();
    return name.Length is >= 3 and <= 16 && tag.Length is >= 3 and <= 5 ? (name, tag) : (null, null);
}


// --- Agents ---------------------------------------------------------------------
// The agents on the players' PCs are the moving parts nobody watches: they
// announce themselves every poll, take their defaults + secrets from here (so
// a friend's install is ServerUrl + Access token and nothing else), and pull
// new builds from ReleaseDir - one publish on the NAS updates every machine.

// --- Agent enrolment ------------------------------------------------------------
// A new machine knocks with only the URL: it generates a key, enrols, and
// waits; the owner approves on the Data page. AgentAuthMiddleware lets
// enroll/ping/release through anonymously and demands an approved key for
// the rest of /api/agent/*. Human management lives under /api/agents
// (behind Access like every other human route).

app.MapAuthEndpoints();

// "Which build is this?" - the question a deploy leaves you with, and the one
// thing here that has to answer without a session, since the site itself is
// behind Access. BuiltUtc is stamped into the image (see Dockerfile) and is
// null on a host run; nothing here is worth hiding.
app.MapGet("/api/version", () => Results.Ok(new
{
    Version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString(),
    BuiltUtc = BuildStamp.BuiltUtc,
    StartedUtc = BuildStamp.StartedUtc,
    app.Environment.EnvironmentName,
}));

// Probes for Docker and whoever runs the stack: liveness is "the process
// answers", readiness adds the registry database and a recent poll pass. Both
// anonymous on purpose - a probe has no cookie, and a 401 is not a health
// verdict.
app.MapGet("/healthz", () => Results.Text("ok"));
app.MapGet("/readyz", async (DatabaseServer server, PollerHeartbeat poller, CancellationToken ct) =>
{
    List<string> problems = [];
    try
    {
        await using var connection = await server.DataSource.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(ct);
    }
    catch (Exception ex)
    {
        problems.Add($"database: {ex.GetBaseException().Message}");
    }
    if (!poller.IsFresh) problems.Add($"poller: no pass since {poller.LastPassUtc:O}");
    return problems is [] ? Results.Ok(new { ready = true }) : Results.Json(new { ready = false, problems }, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapPost("/api/agent/enroll", (EnrollRequest request, HttpContext http, AgentKeyStore keys) =>
{
    if (request.Key is not { Length: >= 32 } || request.Key.Length > 200) return Results.BadRequest(new { error = "key must be 32-200 characters" });
    var (record, created, refusal) = keys.Enroll(request.Key, request.Name ?? "", request.Machine ?? "unknown", http.Connection.RemoteIpAddress?.ToString(), request.Code);
    // Every refusal says what to do about it, and says it in JSON: a bare
    // status code reaches the setup window as "this offers no enrolment - is
    // this a LeagueTracker server?", which sent Ben hunting the wrong fault.
    return refusal switch
    {
        EnrolRefusal.JoinCodeRequired => Results.Json(new { error = "a join code from the owner's Data page is required" }, statusCode: StatusCodes.Status403Forbidden),
        EnrolRefusal.JoinCodeUnusable => Results.Json(new { error = "that join code has been used already or has expired - ask the owner for a fresh one" }, statusCode: StatusCodes.Status403Forbidden),
        EnrolRefusal.TooManyPending => Results.Json(new { error = "too many machines here are waiting for approval - ask the owner to clear the list" }, statusCode: StatusCodes.Status429TooManyRequests),
        not null => Results.Json(new { error = "too many enrolment attempts from this address - wait an hour, then try once with a fresh code" }, statusCode: StatusCodes.Status429TooManyRequests),
        null => Results.Ok(new { record!.Id, Status = record.Status.ToString().ToLowerInvariant(), Created = created }),
    };
});

app.MapGet("/api/agent/enroll/status", (HttpContext http, AgentKeyStore keys) =>
    http.Request.Headers[AgentKeyAuthenticationHandler.HeaderName].FirstOrDefault() is { Length: >= 16 } key && keys.Find(key) is { } record
        ? Results.Ok(new { record.Id, Status = record.Status.ToString().ToLowerInvariant() })
        : Results.NotFound(new { error = "unknown key - enrol first" }));

app.MapGet("/api/agent/ping", (Caller caller) =>
    Results.Ok(new { ok = true, server = "leaguetracker", authenticated = caller.IsAgent }));

// The accounts this machine may act on: a recorder gets its owner's (with
// puuids, so "who was playing" is matched on the identity that never
// renames), a renderer gets everyone's. An unbound key gets everyone's only
// while the rollout flag says so.
app.MapGet("/api/agent/accounts", (AccountRegistry registry, Caller caller) =>
{
    var agent = caller.Agent!;
    var reachable = caller.DiscoverAgentAccounts(registry.All).ToArray();
    return Results.Ok(new
    {
        Default = reachable.FirstOrDefault()?.Slug ?? registry.Default.Slug,
        Role = agent.Role.ToString().ToLowerInvariant(),
        Bound = agent.IsBound,
        // HideLp: the player's PC skips the client's ranked post-game lobby with it.
        Accounts = reachable.Select(a => new { a.Id, a.Slug, a.Label, a.RiotId, a.GameName, a.TagLine, a.Puuid, a.Platform, Region = a.RegionCode, Path = a.UrlPath, Available = initializer.IsReady(a), a.HideLp }),
    });
}).RequireAuthorization(Policies.Agent);

// Unlike render discovery above, gameplay review never inherits a renderer's
// global scope. It sees the enrolled owner's accounts and explicit shared-PC
// grants only. Keeping this as a separate endpoint also means the desktop app
// cannot accidentally render a broad discovery response in the future.
app.MapGet("/api/agent/review/accounts", (AccountRegistry registry, Caller caller) =>
{
    var reachable = caller.DiscoverReviewAccounts(registry.All).ToArray();
    return Results.Ok(new
    {
        Accounts = reachable.Select(a => new { a.Id, a.Slug, a.Label, a.RiotId, a.GameName, a.TagLine, a.Puuid, a.Platform, Region = a.RegionCode, Path = a.UrlPath, Available = initializer.IsReady(a) }),
    });
}).RequireAuthorization(Policies.Agent);

// Human management of machines lives under /api/me (own) and /api/admin
// (all) - see ManagementEndpoints. Nothing under /api/agents any more, so
// no path prefix of the agent slice ever names a human route again.
app.MapManagementEndpoints();

// The key that authenticated selects the per-agent overrides
// (Agent__Profiles__<key id>__...) - by its id, never by the name it chose
// at enrol: any user can mint a key and name it after another machine
// (audit T-N1).
app.MapGet("/api/agent/profile", (Caller caller, AgentRegistry agents, UserStore users) =>
{
    var agent = caller.Agent!;
    var operatorsMachine = agent.IsBound && users.ById(agent.OwnerUserId)?.IsAdmin is true;
    return Results.Ok(agents.ProfileFor(agent.Id, sharedSecrets: operatorsMachine));
}).RequireAuthorization(Policies.Agent);

// The agent's side of "sendlog": the tail of agent.log, filed under the key
// that authenticated - only an approved agent writes here, only as itself.
app.MapPost("/api/agent/log", async (HttpContext http, Caller caller, AgentRegistry agents, CancellationToken ct) =>
{
    using var reader = new StreamReader(http.Request.Body, System.Text.Encoding.UTF8);
    var text = await reader.ReadToEndAsync(ct);
    if (text.Length > 2_000_000) text = text[^2_000_000..];
    var file = agents.StoreLog(caller.Agent!.Id, text);
    return Results.Ok(new { file });
}).RequireAuthorization(Policies.Agent);

// The heartbeat's identity is the key that authenticated it; the name in
// the body is display text at most.
app.MapPost("/api/agent/heartbeat", (AgentHeartbeat beat, Caller caller, AgentRegistry agents) =>
{
    var key = caller.Agent!;
    agents.Record(key, beat);
    var pending = agents.PendingCommand(key.Id);
    return Results.Ok(new { latest = agents.Latest()?.Version, command = pending?.Command, commandToken = pending?.Token });
}).RequireAuthorization(Policies.Agent);

// The waker on the NAS needs one bit - is render work waiting anywhere -
// counted across every account. It knocks with an agent key like any other
// machine: anonymous, this was a full-population scan for anyone on the
// internet to trigger in a loop (audit A5).
app.MapGet("/api/render/pending", async (RenderPendingCount count, CancellationToken ct) =>
    Results.Ok(new { pending = await count.GetAsync(ct) })).RequireAuthorization(Policies.Agent);

app.MapGet("/api/agent/release", (AgentRegistry agents) =>
    agents.Latest() is { } release ? Results.Ok(release) : Results.NoContent());

app.MapGet("/api/agent/release/{file}", (string file, AgentRegistry agents) =>
    agents.ReleasePath(file) is { } path
        ? Results.File(path, file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "application/vnd.microsoft.portable-executable" : "application/zip", file, enableRangeProcessing: true)
        : Results.NotFound());

// Not MapFallbackToFile: it answered unknown /api paths and missing files
// with index.html and a 200, so an API client got HTML and an old hashed
// chunk reference was parsed as a script.
var spaIndex = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
var assetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    ".js", ".mjs", ".css", ".map", ".json", ".txt", ".xml", ".ico", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp",
    ".woff", ".woff2", ".ttf", ".otf", ".webmanifest", ".mp4", ".webm", ".zip", ".exe",
};
app.MapFallback((HttpContext http) =>
{
    var path = http.Request.Path;
    if (path.StartsWithSegments("/api")) return Results.Problem($"No API route at {path}", statusCode: 404, title: "Not found");
    var looksLikeFile = Path.GetExtension(path.Value ?? "") is { Length: > 1 } extension && assetExtensions.Contains(extension);
    if (looksLikeFile || spaIndex.PhysicalPath is null) return Results.NotFound();
    http.Response.Headers.CacheControl = "no-cache";
    return Results.File(spaIndex.PhysicalPath, "text/html");
});

app.Run();

// Beside the registry database, by the same resolution rule - one folder to
// back up, and a host run keeps its keys in the repo's data folder too.
static string DataProtectionKeyDir(WebApplicationBuilder builder)
{
    var configured = builder.Configuration["Accounts:DataRoot"]
        ?? builder.Configuration["Accounts:List:0:DataDir"]
        ?? builder.Configuration["Riot:DataDir"]
        ?? "data";
    var root = Path.IsPathRooted(configured) ? configured : Path.Combine(builder.Environment.ContentRootPath, configured);
    var keys = Path.Combine(root, "keys");
    Directory.CreateDirectory(keys);
    return keys;
}

void MapAccountApi(RouteGroupBuilder api)
{
api.AddEndpointFilter(RequireAvailableAccount);
// Every endpoint sits in the group of the policy it needs; the groups share
// the account prefix and the availability filter, and differ only in who
// may call. Read = Riot-derived data (public once Auth:PublicReads is on),
// Owner = the account's owner or an admin, Media = recordings/clips/renders
// (owner-only unless the owner shares them), the agent groups = machines
// with an approved key bound to the right owner or role.
var read = api.MapGroup("").RequireAuthorization(Policies.Read);
var owner = api.MapGroup("").RequireAuthorization(Policies.Owner);
var media = api.MapGroup("").RequireAuthorization(Policies.MediaRead);
var recorder = api.MapGroup("").RequireAuthorization(Policies.AgentRecorder);
var render = api.MapGroup("").RequireAuthorization(Policies.AgentRender);
var renderRead = api.MapGroup("").RequireAuthorization(Policies.RenderRead);

// --- Status ---------------------------------------------------------------------

read.MapGet("/status", async (AccountContext acct, Caller caller, LeagueDbContext db, LpService lp, TrackedPlayerService player, IRiotKeyProvider keys, JobStatusService jobs, ReplayArchiveService replays, AgentRegistry agents, CancellationToken ct) =>
{
    var solo = await lp.GetLatestAsync("Solo/Duo", ct);
    var flex = await lp.GetLatestAsync("Flex", ct);
    var hasMatches = await db.Matches.AnyAsync(ct);
    // Operational state (key, running job, this owner's machines) is the
    // owner's business; visitors get the public figures only.
    var manages = caller.Owns(acct.Current) && caller.IsUser;
    return Results.Ok(new
    {
        player.RiotId,
        Account = new { acct.Current.Id, Owned = acct.Current.IsOwned, acct.Current.MediaPublic },
        ApiKeyConfigured = manages ? keys.GetKey() is not null : (bool?)null,
        Matches = await db.Matches.CountAsync(ct),
        RankedMatches = await db.Matches.CountAsync(m => m.IsRanked, ct),
        Deaths = await db.Deaths.CountAsync(ct),
        LpSnapshots = await db.LpSnapshots.CountAsync(ct),
        Replays = replays.ArchivedMatchIds().Count,
        Patches = await Reports.PatchesAsync(db, ct),
        DateFrom = hasMatches ? (await db.Matches.MinAsync(m => m.GameCreationUtc, ct)).ToString("yyyy-MM-dd") : null,
        DateTo = hasMatches ? (await db.Matches.MaxAsync(m => m.GameCreationUtc, ct)).ToString("yyyy-MM-dd") : null,
        HideLp = acct.Current.HideLp,
        Ranks = new[] { solo, flex }.Where(s => s is not null && !acct.Current.HideLp).Select(s => new
        {
            s!.Queue, s.Tier, s.Division, s.Lp, s.Wins, s.Losses, s.RankValue,
            Label = $"{s.Tier} {s.Division} {s.Lp} LP",
            AsOfUtc = s.TimestampUtc,
        }),
        Job = manages ? jobs.Snapshot() : null,
        Agents = manages ? agents.SnapshotFor(acct.Current.OwnerUserId, caller.IsAdmin) : [],
    });
});

// The owner's dials for the profile: whether recordings show to visitors,
// whether LP/rank stays private, the display name in the switcher.
owner.MapPut("/settings", (AccountSettingsRequest request, AccountContext acct) =>
{
    acct.Registry.Update(acct.Current, a =>
    {
        if (request.MediaPublic is { } media) a.MediaPublic = media;
        if (request.HideLp is { } hide) a.HideLp = hide;
        if (request.DisplayName is { } name) a.DisplayName = name.Trim()[..Math.Min(name.Trim().Length, 40)];
    });
    return Results.Ok(new { acct.Current.Id, acct.Current.MediaPublic, acct.Current.HideLp, acct.Current.DisplayName });
});

// The game being played right now (spectator-v5, refreshed by the poller).
read.MapGet("/live", (AccountContext acct, LiveGameState live) =>
    live.Current is { } g
        ? Results.Ok(new
        {
            g.MatchId, g.QueueId, Queue = RankMath.QueueName(g.QueueId),
            g.StartedUtc, g.ClockStartUtc, g.DetectedUtc, g.MyChampionId, g.MyTeamId,
            AvgAllyRank = !acct.Current.HideLp && g.AvgAllyRankValue is { } ally ? RankMath.ToLabel(ally) : null,
            AvgEnemyRank = !acct.Current.HideLp && g.AvgEnemyRankValue is { } enemy ? RankMath.ToLabel(enemy) : null,
            RankGapLp = !acct.Current.HideLp && g is { AvgAllyRankValue: { } a, AvgEnemyRankValue: { } e } ? (int?)Math.Round(e - a) : null,
            Participants = g.Participants.Select(p => new { p.ChampionId, p.TeamId, p.RiotId, p.IsMe }),
        })
        : Results.NoContent());

// --- Matches --------------------------------------------------------------------

read.MapGet("/matches", async (AccountContext acct, LeagueDbContext db, ReplayArchiveService replays, int page = 1, int pageSize = 20, bool? ranked = null,
    string? champion = null, string? opponent = null, string? role = null, string? queue = null, string? patch = null, CancellationToken ct = default) =>
{
    var query = db.Matches.AsNoTracking();
    if (ranked is not null) query = query.Where(m => m.IsRanked == ranked);
    if (champion is { Length: > 0 }) query = query.Where(m => m.Champion == champion);
    if (opponent is { Length: > 0 }) query = query.Where(m => m.OpponentChampion == opponent);
    if (role is { Length: > 0 })
    {
        var normalized = role.ToUpperInvariant();
        query = query.Where(m => m.Position == normalized);
    }
    if (queue is { Length: > 0 })
    {
        // An unknown family is a 400, not "everything" - silently returning all
        // matches reads as "this player has 400 Arena games".
        if (RankMath.QueueFamily(queue) is not { } queueIds) return Results.BadRequest(new { error = $"Unknown queue '{queue}'" });
        query = query.Where(m => queueIds.Contains(m.QueueId));
    }
    // Patches are major.minor; GameVersion carries the full build number.
    if (patch is { Length: > 0 }) query = query.Where(m => m.GameVersion.StartsWith(patch + "."));

    var total = await query.CountAsync(ct);
    var items = await query
        .OrderByDescending(m => m.GameEndUtc)
        .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 200)).Take(Math.Clamp(pageSize, 1, 200))
        .ToListAsync(ct);

    // Per-row participant context: my loadout, plus the role companions for the
    // matchup block (mid/top pair with junglers, bot with supports,
    // support with bot carries, junglers with mid).
    var ids = items.Select(m => m.Id).ToList();
    var participants = (await db.Participants.AsNoTracking()
            .Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.Champion, p.Position, p.IsAlly, p.IsMe, p.Items, p.Summoner1Id, p.Summoner2Id })
            .ToListAsync(ct))
        .GroupBy(p => p.MatchId)
        .ToDictionary(g => g.Key, g => g.ToList());

    static string CompanionRole(string myPosition) => myPosition switch
    {
        "BOTTOM" => "UTILITY",
        "UTILITY" => "BOTTOM",
        "JUNGLE" => "MIDDLE",
        _ => "JUNGLE",
    };

    var archived = replays.ArchivedMatchIds();
    return Results.Ok(new
    {
        total,
        items = items.Select(m =>
        {
            var ps = participants.GetValueOrDefault(m.Id);
            var mine = ps?.FirstOrDefault(p => p.IsMe);
            var role = CompanionRole(m.Position);
            return MatchListItem(m, mine?.Items, mine?.Summoner1Id, mine?.Summoner2Id,
                archived.Contains(m.Id),
                myCompanion: ps?.FirstOrDefault(p => p.IsAlly && !p.IsMe && p.Position == role)?.Champion,
                enemyCompanion: ps?.FirstOrDefault(p => !p.IsAlly && p.Position == role)?.Champion,
                companionRole: role,
                hideLp: acct.Current.HideLp);
        }),
    });
});

// Filter options for the match list: every champion/opponent with game counts,
// plus the patches - so the pickers only ever offer values that exist.
read.MapGet("/matches/facets", async (LeagueDbContext db, CancellationToken ct) =>
{
    var champions = await db.Matches.AsNoTracking()
        .GroupBy(m => m.Champion)
        .Select(g => new { Name = g.Key, Count = g.Count() })
        .OrderByDescending(x => x.Count).ThenBy(x => x.Name)
        .ToListAsync(ct);
    var opponents = await db.Matches.AsNoTracking()
        .Where(m => m.OpponentChampion != null && m.OpponentChampion != "")
        .GroupBy(m => m.OpponentChampion!)
        .Select(g => new { Name = g.Key, Count = g.Count() })
        .OrderByDescending(x => x.Count).ThenBy(x => x.Name)
        .ToListAsync(ct);
    return Results.Ok(new
    {
        Champions = champions,
        Opponents = opponents,
        Patches = await Reports.PatchesAsync(db, ct),
    });
});

// The archived official .rofl for a game (playable in the client on the same patch).
renderRead.MapGet("/matches/{id}/replay", (string id, ReplayArchiveService replays) =>
    replays.PathFor(id) is { } path
        ? Results.File(path, "application/octet-stream", $"{id}.rofl")
        : Results.NotFound());

// The planned highlight windows for a game and whether each mp4 has landed yet.
media.MapGet("/matches/{id}/clips", async (AccountContext acct, string id, ClipService clips, CancellationToken ct) =>
{
    var plan = await clips.LoadPlanAsync(id, ct);
    return Results.Ok(plan is null
        ? []
        : plan.Windows.Select(w => new
        {
            w.Index, w.Label, w.StartSec, w.EndSec, w.Events, w.Kind, w.CameraChampion,
            Url = $"/api/a/{acct.UrlSegment}/matches/{id}/clips/{w.Index}",
            Ready = clips.ClipPath(id, w.Index) is not null,
        }));
});

// Range processing on: the <video> scrub bar needs partial requests.
media.MapGet("/matches/{id}/clips/{index:int}", (string id, int index, ClipService clips) =>
    clips.ClipPath(id, index) is { } path
        ? Results.File(path, "video/mp4", enableRangeProcessing: true)
        : Results.NotFound());

// Drop one bad clip (e.g. the render silently captured a hung replay); the
// window re-enters the render queue and the agent re-creates just that mp4.
owner.MapDelete("/matches/{id}/clips/{index:int}", (string id, int index, ClipService clips) =>
    clips.DeleteClip(id, index) ? Results.Ok() : Results.NotFound());

media.MapGet("/matches/{id}/clips/status", (string id, ClipService clips, IOptions<MediaRetentionOptions> retention) =>
    Results.Ok(new
    {
        Kept = clips.IsKept(id),
        Expiry = clips.Expiry(id),
        retention.Value.ClipPatches,
    }));

owner.MapPost("/matches/{id}/clips/keep", (string id, ClipService clips, UploadQuota quota) =>
{
    var (kept, error) = clips.ToggleKeep(id, quota.MaxKeptBytes);
    return error is null ? Results.Ok(new { kept }) : Results.Conflict(new { error });
});

// --- Live-game VODs (recorded by the agent while the player was in game) ---------

media.MapGet("/matches/{id}/vod/status", (string id, bool? includeApm, VodService vods) =>
    Results.Ok(vods.Status(id, includeApm ?? true)));

media.MapGet("/matches/{id}/vod", (string id, VodService vods) =>
    vods.VideoPath(id) is { } path
        ? Results.File(path, "video/mp4", enableRangeProcessing: true)
        : Results.NotFound());

media.MapGet("/matches/{id}/vod/thumb", (string id, VodService vods) =>
    vods.ThumbPath(id) is { } path
        ? Results.File(path, "image/jpeg")
        : Results.NotFound());

owner.MapDelete("/matches/{id}/vod", (string id, VodService vods) =>
{
    vods.Delete(id);
    return Results.Ok();
});

// The match's YouTube upload (storage-free review mode: the video lives on
// YouTube, the tracker keeps only markers/APM data). Empty url = unlink.
// Which game was being played in a window of wall time: how a recorder
// re-attaches footage that lost its sidecar (and with it the match id) - the
// segment file's creation and last-write times bracket the game.
recorder.MapGet("/matches/at", async (AccountContext acct, LeagueDbContext db, DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
{
    var from = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc).AddMinutes(-5);
    var to = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc).AddMinutes(5);
    var items = await db.Matches.AsNoTracking()
        .Where(m => m.GameCreationUtc <= to && m.GameEndUtc >= from)
        .OrderBy(m => m.GameCreationUtc)
        .Select(m => new { m.Id, m.GameCreationUtc, m.GameEndUtc, m.QueueId, m.Champion, m.Win })
        .ToListAsync(ct);
    return Results.Ok(new { player = acct.Current.RiotId, matches = items });
});

recorder.MapPost("/matches/{id}/vod/link", async (string id, HttpRequest request, VodService vods, LeagueDbContext db, YouTubeChapterService chapters, CancellationToken ct) =>
{
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == id, ct)) return Results.NotFound();
    using var doc = await System.Text.Json.JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
    var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString()?.Trim() : null;
    if (url is { Length: > 0 } && !System.Text.RegularExpressions.Regex.IsMatch(
            url, @"^https://(www\.)?(youtube\.com/(watch\?|shorts/)|youtu\.be/)"))
    {
        return Results.BadRequest(new { error = "that does not look like a YouTube video link" });
    }
    var previous = vods.ReadLink(id);
    vods.SaveLink(id, url);
    // The agent says whether the upload carried the chapters; a link without
    // them is left to the nightly sweep, never written mid-evening while the
    // day's uploads still need the quota. A different video starts over.
    if (url is { Length: > 0 } && doc.RootElement.TryGetProperty("chapters", out var carried) && carried.ValueKind is System.Text.Json.JsonValueKind.True)
    {
        chapters.MarkWrittenAtUpload(id);
    }
    else if (url != previous)
    {
        chapters.ClearStamp(id);
    }
    return Results.Ok(vods.Status(id));
});

// The YouTube description for a game about to be uploaded: the chapters
// from the review reel on the recording's clock. 204 = not yet (the timeline
// or the recording's sidecar is still on the way, or the reel is too thin) -
// the agent uploads without chapters and the nightly sweep adds them. No
// sidecar, no clock map: times baked into an upload must not be guesses.
recorder.MapGet("/matches/{id}/youtube/description", async (string id, LeagueDbContext db, VodService vods, YouTubeChapterService chapters, CancellationToken ct) =>
{
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == id, ct)) return Results.NotFound();
    if (vods.MetaPath(id) is null) return Results.NoContent();
    var text = await chapters.DescribeAsync(id, ct);
    return text.Description is { } description ? Results.Ok(new { description }) : Results.NoContent();
});

// Agent-facing uploads. The mp4 is only accepted for a match this tracker
// knows - the one agent serves several trackers and offers each VOD to all
// of them; the owning tracker is the one whose db has the match.
recorder.MapPut("/vods/{matchId}", async (string matchId, HttpRequest request, VodService vods, UploadQuota quota, LeagueDbContext db, CancellationToken ct) =>
{
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == matchId, ct)) return Results.NotFound();
    if (vods.TargetPath(matchId, "vod.mp4") is not { } target) return Results.BadRequest();
    return await StoreUploadAsync(request, target, quota, quota.MaxVodBytes, ct);
});

// Chunked variant of the mp4 upload: Cloudflare caps request bodies around
// 100MB, so a multi-GB VOD arrives as ordered 64MB pieces appended at their
// offset, then an atomic commit that checks the assembled size.
recorder.MapPut("/vods/{matchId}/chunk", async (string matchId, long offset, HttpRequest request, VodService vods, UploadQuota quota, LeagueDbContext db, CancellationToken ct) =>
{
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == matchId, ct)) return Results.NotFound();
    if (vods.TargetPath(matchId, "vod.mp4.part") is not { } part) return Results.BadRequest();
    return await AppendChunkAsync(request, part, offset, quota, quota.MaxVodBytes, ct);
});

recorder.MapPost("/vods/{matchId}/commit", (string matchId, long size, VodService vods) =>
    CommitChunks(vods.TargetPath(matchId, "vod.mp4"), size));

// Sidecar pieces (small): recording metadata, input telemetry, thumbnail.
// Accepted for any known match WITHOUT requiring the mp4 - in the
// YouTube-hosted mode these are the only bytes the tracker ever stores.
recorder.MapPut("/vods/{matchId}/{file}", async (string matchId, string file, HttpRequest request, VodService vods, UploadQuota quota, LeagueDbContext db, CancellationToken ct) =>
{
    var name = file switch
    {
        "meta" => "meta.json",
        "events" => "events.csv.gz",
        "thumb" => "thumb.jpg",
        _ => null,
    };
    var match = await db.Matches.AsNoTracking().Where(m => m.Id == matchId).Select(m => new { m.DurationSec }).FirstOrDefaultAsync(ct);
    if (name is null || match is null) return Results.NotFound();
    // Telemetry is checked line by line against the recording's length on the
    // way in (audit N16); the other sidecars are just bounded files.
    if (name is "events.csv.gz")
    {
        using var reservation = quota.Reserve(request.ContentLength, quota.MaxSidecarBytes);
        if (reservation.Refusal is { } refused) return Refuse(refused);
        request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = quota.MaxSidecarBytes;
        try
        {
            return await vods.StoreTelemetryAsync(matchId, new BudgetedStream(request.Body, reservation.Budget), match.DurationSec, ct) is { } rejected
                ? Results.BadRequest(new { error = rejected.Error })
                : Results.Ok();
        }
        catch (UploadBudgetExceededException)
        {
            return Refuse(reservation.Exceeded);
        }
    }
    return await StoreUploadAsync(request, vods.TargetPath(matchId, name)!, quota, quota.MaxSidecarBytes, ct);
});

// --- Full-game renders (opt-in per match; retention-swept unless kept) ----------

media.MapGet("/matches/{id}/fullgame/status", (string id, FullGameService full, RenderLeaseService leases) =>
    Results.Ok(full.Status(id, leases)));

media.MapGet("/matches/{id}/fullgame", (string id, FullGameService full) =>
    full.VideoPath(id) is { } path
        ? Results.File(path, "video/mp4", enableRangeProcessing: true)
        : Results.NotFound());

owner.MapPost("/matches/{id}/fullgame", (string id, FullGameService full, RenderLeaseService leases) =>
    full.Request(id) is { } error
        ? Results.BadRequest(new { error })
        : Results.Ok(full.Status(id, leases)));

owner.MapPost("/matches/{id}/fullgame/keep", (string id, FullGameService full, RenderLeaseService leases) =>
{
    full.ToggleKeep(id);
    return Results.Ok(full.Status(id, leases));
});

owner.MapDelete("/matches/{id}/fullgame", (string id, FullGameService full) =>
{
    full.Delete(id);
    return Results.Ok();
});

// --- Highlights (the post-game review filmed from the replay, every recent game) ---

media.MapGet("/matches/{id}/highlights/status", async (string id, HighlightsService highlights, RenderLeaseService leases, CancellationToken ct) =>
    Results.Ok(await highlights.StatusAsync(id, leases, ct)));

media.MapGet("/matches/{id}/highlights", (string id, HighlightsService highlights) =>
    highlights.VideoPath(id) is { } path
        ? Results.File(path, "video/mp4", enableRangeProcessing: true)
        : Results.NotFound());

owner.MapPost("/matches/{id}/highlights", async (string id, HighlightsService highlights, RenderLeaseService leases, CancellationToken ct) =>
    highlights.Request(id) is { } error
        ? Results.BadRequest(new { error })
        : Results.Ok(await highlights.StatusAsync(id, leases, ct)));

owner.MapPost("/matches/{id}/highlights/keep", async (string id, HighlightsService highlights, ClipService clips, UploadQuota quota, RenderLeaseService leases, CancellationToken ct) =>
    highlights.ToggleKeep(id, clips.KeptBytes(), quota.MaxKeptBytes) is { } error
        ? Results.Conflict(new { error })
        : Results.Ok(await highlights.StatusAsync(id, leases, ct)));

owner.MapDelete("/matches/{id}/highlights", async (string id, HighlightsService highlights, RenderLeaseService leases, CancellationToken ct) =>
{
    highlights.Expire(id, "deleted");
    return Results.Ok(await highlights.StatusAsync(id, leases, ct));
});

// Disk usage per artifact family - keeps the storage cost of renders visible.
owner.MapGet("/storage", async (DataPaths paths, LeagueDbContext db, UploadQuota quota, ClipService clips, PatchReference patches,
    IOptions<MediaRetentionOptions> retention, CancellationToken ct) =>
{
    static double DirMb(string dir) => Directory.Exists(dir)
        ? Math.Round(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024.0 / 1024.0, 1)
        : 0;
    static double Gb(long bytes) => Math.Round(bytes / 1024.0 / 1024 / 1024, 1);
    var headroom = quota.Headroom();
    return Results.Ok(new
    {
        RawGamesMb = DirMb(Path.Combine(paths.DataDir, "games")),
        ReplaysMb = DirMb(Path.Combine(paths.DataDir, "replays")),
        ClipsMb = DirMb(Path.Combine(paths.DataDir, "clips")),
        FullGamesMb = DirMb(Path.Combine(paths.DataDir, "fullgames")),
        HighlightsMb = DirMb(Path.Combine(paths.DataDir, "highlights")),
        VodsMb = DirMb(Path.Combine(paths.DataDir, "vods")),
        DatabaseMb = Math.Round(await db.Database.SqlQueryRaw<long>(DatabaseServer.SchemaBytesSql).SingleAsync(ct) / 1024.0 / 1024.0, 1),
        KeptClipsMb = Math.Round(clips.KeptBytes() / 1024.0 / 1024, 1),
        MediaGb = Gb(headroom.MediaBytes),
        AllowanceGb = Gb(headroom.AllowanceBytes),
        KeptAllowanceGb = Gb(quota.MaxKeptBytes),
        // What the tracker sees, not the pool: a dataset quota shows up here.
        DiskFreeGb = Gb(headroom.FreeBytes),
        DiskFloorGb = Gb(headroom.FloorBytes),
        CurrentPatch = (await patches.PatchesNewestFirstAsync(ct))?.FirstOrDefault(),
        retention.Value.ClipPatches,
        retention.Value.ReplayPatches,
    });
});

// --- Render jobs (served to the render agent on the gaming PC) -------------------

renderRead.MapGet("/render/queue", async (ClipService clips, FullGameService full, HighlightsService highlights, RenderLeaseService leases, CancellationToken ct) =>
    Results.Ok((await clips.QueueAsync(leases, ct)).Concat(await full.QueueRowsAsync(leases, ct)).Concat(await highlights.QueueRowsAsync(leases, ct))));

// Claim the next renderable job. Clip jobs first (cheap, automatic, serve the
// review loop), then explicit full-game requests. The plan manifest is written
// at claim time so uploads can be validated against it.
render.MapPost("/render/next", async (AccountContext acct, ClipService clips, FullGameService full, HighlightsService highlights, RenderLeaseService leases,
    ReplayArchiveService replays, VodService vods, LeagueDbContext db, Caller caller, string? kinds = null, CancellationToken ct = default) =>
{
    // The lease is held by the key that authenticated - never a name the
    // caller chose (audit T-M1).
    var agent = caller.Agent!.Id;
    // The agent locks the replay camera onto this player (names as they were at
    // game time, from the stored participant row).
    async Task<(string? Name, string? Champion)> CameraTargetAsync(string matchId)
    {
        var me = await db.Participants.AsNoTracking()
            .Where(p => p.MatchId == matchId && p.IsMe)
            .Select(p => new { p.RiotId, p.Champion })
            .FirstOrDefaultAsync(ct);
        return (me?.RiotId is { Length: > 0 } riotId ? riotId.Split('#')[0] : null, me?.Champion);
    }

    var archived = replays.ArchivedMatchIds();
    var candidates = await db.Matches.AsNoTracking()
        .Where(m => archived.Contains(m.Id) && m.HasTimeline)
        .OrderByDescending(m => m.GameEndUtc)
        .Select(m => m.Id)
        .ToListAsync(ct);

    foreach (var matchId in candidates)
    {
        if (clips.FailReason(matchId) is not null || clips.Expiry(matchId) is not null || leases.IsLeased($"clips:{matchId}")) continue;
        // A match with VOD review data (recorded mp4 or a YouTube link) earns
        // only its "fight" windows - the team fights the player was NOT in,
        // which the VOD's own POV can never show. Their kill/death windows
        // would duplicate footage already on YouTube. Matches without VOD
        // data (agentless trackers, unrecorded queues, failed captures)
        // render everything, and explicit full-game requests below always run.
        var vodCovered = vods.HasVod(matchId) || vods.ReadLink(matchId) is not null;
        // The saved plan is the manifest existing clips were rendered against
        // - recomputing could renumber windows and mislabel surviving files.
        var plan = await clips.LoadPlanAsync(matchId, ct) ?? await clips.PlanAsync(matchId, ct);
        if (plan is not { Windows.Count: > 0 }) continue;
        // Only windows without an mp4: deleting a single bad clip on the match
        // page re-renders just that window, keeping the good ones. Windows the
        // agent reported unrenderable stay out of the job: asking again
        // reproduces the same hang or missing target every time.
        var unrenderable = clips.UnrenderableWindows(matchId);
        var missing = plan.Windows.Where(w => clips.ClipPath(matchId, w.Index) is null
            && !unrenderable.ContainsKey(w.Index)
            && (!vodCovered || w.Kind is "fight")).ToList();
        if (missing is not { Count: > 0 }) continue;
        if (!leases.TryClaim($"clips:{matchId}", agent)) continue;
        await clips.SavePlanAsync(plan, ct);
        var (myName, myChampion) = await CameraTargetAsync(matchId);
        return Results.Ok(new
        {
            Kind = "clips",
            plan.MatchId, plan.GameVersion, plan.DurationSec,
            ReplayUrl = $"/api/a/{acct.UrlSegment}/matches/{plan.MatchId}/replay",
            MyName = myName,
            MyChampion = myChampion,
            Windows = missing,
        });
    }

    foreach (var matchId in full.PendingRequests())
    {
        if (!archived.Contains(matchId) || leases.IsLeased($"full:{matchId}")) continue;
        var match = await db.Matches.AsNoTracking().FirstOrDefaultAsync(m => m.Id == matchId, ct);
        if (match is null || !leases.TryClaim($"full:{matchId}", agent, RenderLeaseService.FullGameLease(match.DurationSec))) continue;
        var (myName, myChampion) = await CameraTargetAsync(matchId);
        return Results.Ok(new
        {
            Kind = "full",
            MatchId = matchId, match.GameVersion, match.DurationSec,
            ReplayUrl = $"/api/a/{acct.UrlSegment}/matches/{matchId}/replay",
            MyName = myName,
            MyChampion = myChampion,
            Windows = new[] { new ClipWindow(0, 0, (int)match.DurationSec, "full", []) },
        });
    }

    // Last: automatic and the longest of the routine jobs, so nothing waits
    // behind them. Only for an agent that says it can join the moments - an
    // older one would upload them as clips.
    if (kinds?.Split(',').Contains("highlights") is not true) return Results.NoContent();
    foreach (var game in await highlights.CandidatesAsync(null, ct))
    {
        if (leases.IsLeased(HighlightsService.LeaseKey(game.MatchId))) continue;
        if (await highlights.WindowsAsync(game.MatchId, ct) is not { Count: > 0 } windows) continue;
        if (!leases.TryClaim(HighlightsService.LeaseKey(game.MatchId), agent, HighlightsService.LeaseFor(windows))) continue;
        var (myName, myChampion) = await CameraTargetAsync(game.MatchId);
        return Results.Ok(new
        {
            Kind = "highlights",
            game.MatchId, game.GameVersion, game.DurationSec,
            ReplayUrl = $"/api/a/{acct.UrlSegment}/matches/{game.MatchId}/replay",
            MyName = myName,
            MyChampion = myChampion,
            Windows = windows,
        });
    }

    return Results.NoContent();
});

render.MapPut("/render/{matchId}/full", async (string matchId, HttpRequest request, FullGameService full, UploadQuota quota, LeagueDbContext db, CancellationToken ct) =>
{
    if (full.VideoTargetPath(matchId) is not { } target) return Results.NotFound();
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == matchId, ct)) return Results.NotFound();
    return await StoreUploadAsync(request, target, quota, quota.MaxRenderBytes, ct);
});

render.MapPut("/render/{matchId}/highlights/chunk", async (string matchId, long offset, HttpRequest request, HighlightsService highlights, UploadQuota quota, LeagueDbContext db, CancellationToken ct) =>
{
    if (highlights.VideoTargetPath(matchId) is not { } target) return Results.NotFound();
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == matchId, ct)) return Results.NotFound();
    return await AppendChunkAsync(request, target + ".part", offset, quota, quota.MaxRenderBytes, ct);
});

render.MapPost("/render/{matchId}/highlights/commit", (string matchId, long size, HighlightsService highlights) =>
    CommitChunks(highlights.VideoTargetPath(matchId), size));

render.MapPut("/render/{matchId}/clips/{index:int}", async (string matchId, int index, HttpRequest request, ClipService clips, UploadQuota quota, CancellationToken ct) =>
{
    var plan = await clips.LoadPlanAsync(matchId, ct);
    if (plan is null || index < 0 || index >= plan.Windows.Count) return Results.NotFound();
    // A job that outlived its lease and its match's retention window.
    if (clips.Expiry(matchId) is not null) return Results.Json(new { error = "these clips expired; the match is off the render queue" }, statusCode: StatusCodes.Status410Gone);
    return await StoreUploadAsync(request, clips.ClipTargetPath(matchId, index), quota, quota.MaxClipBytes, ct);
});

render.MapPost("/render/{matchId}/complete", (string matchId, RenderLeaseService leases, ClipService clips, FullGameService full, HighlightsService highlights, string kind = "clips") =>
{
    if (kind is "full") full.CompleteRequest(matchId);
    else if (kind is "highlights") highlights.Complete(matchId);
    else clips.ClearFailed(matchId);
    leases.Release($"{kind}:{matchId}");
    return Results.Ok();
});

// The agent proved these windows can never render (the replay simulation
// hangs at the spot, a camera target the replay doesn't know): record the
// verdict so the match completes with a named gap instead of failing forever,
// and render/next stops asking for them. An owner retry lifts it.
render.MapPost("/render/{matchId}/unrenderable", async (string matchId, Dictionary<int, string> windows, ClipService clips, string kind = "clips", CancellationToken ct = default) =>
{
    if (kind is not "clips" || windows is not { Count: > 0 }) return Results.BadRequest();
    await clips.MarkUnrenderableAsync(matchId, windows, ct);
    return Results.Ok();
});

render.MapPost("/render/{matchId}/fail", async (string matchId, HttpRequest request, RenderLeaseService leases, ClipService clips, FullGameService full, HighlightsService highlights, string kind = "clips", CancellationToken ct = default) =>
{
    using var reader = new StreamReader(request.Body);
    var error = await reader.ReadToEndAsync(ct);
    error = error is { Length: > 0 } ? error.Trim() : "unknown";
    if (kind is "full") full.MarkFailed(matchId, error);
    else if (kind is "highlights") highlights.MarkFailed(matchId, error);
    else await clips.MarkFailedAsync(matchId, error, ct);
    leases.Release($"{kind}:{matchId}");
    return Results.Ok();
});

// A restarting agent frees the leases a dead previous incarnation of itself
// took to its grave, so interrupted jobs re-queue immediately instead of
// waiting out the 30-minute lease.
render.MapPost("/render/release-stale", (Caller caller, RenderLeaseService leases) =>
    Results.Ok(new { released = leases.ReleaseAgent(caller.Agent!.Id) }));

// Riot stopped serving replays to the tracker, so agents fetch them through
// their League client: this is the shopping list, the PUT below the delivery.
render.MapGet("/render/replays/wanted", async (ClipService clips, PatchReference patches,
    IOptions<MediaRetentionOptions> retention, CancellationToken ct) =>
    Results.Ok(await clips.WantedReplaysAsync(await patches.PatchesNewestFirstAsync(ct), retention.Value.ReplayPatches, ct)));

render.MapPut("/matches/{id}/replay", async (string id, HttpRequest request, ReplayArchiveService replays,
    LeagueDbContext db, UploadQuota quota, CancellationToken ct) =>
{
    if (replays.UploadStagingPath(id) is not { } staging) return Results.NotFound();
    if (!await db.Matches.AsNoTracking().AnyAsync(m => m.Id == id, ct)) return Results.NotFound();
    var stored = await StoreUploadAsync(request, staging, quota, MaxReplayBytes, ct);
    if (!File.Exists(staging)) return stored;
    return await replays.AcceptUploadAsync(id, staging, ct)
        ? stored
        : Results.BadRequest(new { error = "not a League replay file" });
});

render.MapPost("/matches/{id}/replay/unavailable", async (string id, HttpRequest request, ReplayArchiveService replays, CancellationToken ct) =>
{
    using var reader = new StreamReader(request.Body);
    var reason = (await reader.ReadToEndAsync(ct)).Trim();
    return await replays.MarkUnavailableAsync(id, reason is { Length: > 0 } ? reason[..Math.Min(reason.Length, 200)] : "unknown", ct)
        ? Results.Ok()
        : Results.NotFound();
});


// Re-queues the match: clears the failed marker AND deletes any existing
// clips, so both failed and badly-rendered matches get picked up again.
owner.MapPost("/render/{matchId}/dismiss", (string matchId, ClipService clips, FullGameService full, HighlightsService highlights, string kind = "clips") =>
    (kind is "full" ? full.Dismiss(matchId) : kind is "highlights" ? highlights.Dismiss(matchId) : clips.Dismiss(matchId)) ? Results.Ok() : Results.NotFound());

// keep=true: lift the failure and let render/next fill in the windows that
// never landed (a job that died mid-way); default re-renders the lot.
owner.MapPost("/render/{matchId}/retry", (string matchId, ClipService clips, FullGameService full, HighlightsService highlights, string kind = "clips", bool keep = false) =>
{
    if (kind is "full") full.Request(matchId);
    else if (kind is "highlights") highlights.Request(matchId, redo: !keep);
    else
    {
        clips.ClearFailed(matchId);
        clips.ClearUnrenderable(matchId);
        clips.ClearExpiry(matchId);
        if (!keep) clips.DeleteClips(matchId);
    }
    return Results.Ok();
});

read.MapGet("/matches/{id}", async (AccountContext acct, string id, LeagueDbContext db, ReplayArchiveService replays, CancellationToken ct) =>
{
    // Four collection includes in one query = a cartesian product across all of
    // them (millions of rows per match on SQLite). Split runs one query each.
    var match = await db.Matches.AsNoTracking()
        .AsSplitQuery()
        .Include(m => m.Participants.OrderBy(p => p.ParticipantId))
        .Include(m => m.DeathEvents.OrderBy(d => d.TimeSec)).ThenInclude(d => d.DamageInstances)
        .Include(m => m.ObjectiveEvents.OrderBy(o => o.TimeSec))
        .Include(m => m.ItemEvents.OrderBy(i => i.TimeSec))
        .FirstOrDefaultAsync(m => m.Id == id, ct);
    if (match is null) return Results.NotFound();

    var champByPid = match.Participants.ToDictionary(p => p.ParticipantId, p => p.Champion);
    // The player's killing blows. DeathEvents carry the analytics; kills only
    // need to exist as review moments (the VOD card jumps to them), so
    // timestamp + victim is the whole story.
    var myPid = match.Participants.FirstOrDefault(p => p.IsMe)?.ParticipantId;
    var myKills = myPid is not { } pid
        ? []
        : await db.KillEvents.AsNoTracking()
            .Where(k => k.MatchId == id && k.KillerParticipantId == pid)
            .OrderBy(k => k.TimeSec)
            .ToListAsync(ct);
    object TeamObjectives(bool mine) => new
    {
        Towers = match.ObjectiveEvents.Count(o => o.Kind is "TOWER" && o.ByMyTeam == mine),
        Inhibitors = match.ObjectiveEvents.Count(o => o.Kind is "INHIBITOR" && o.ByMyTeam == mine),
        Dragons = match.ObjectiveEvents.Count(o => o.Kind is "DRAGON" && o.ByMyTeam == mine),
        Barons = match.ObjectiveEvents.Count(o => o.Kind is "BARON" && o.ByMyTeam == mine),
        Heralds = match.ObjectiveEvents.Count(o => o.Kind is "HERALD" && o.ByMyTeam == mine),
        Grubs = match.ObjectiveEvents.Count(o => o.Kind is "GRUBS" && o.ByMyTeam == mine),
        Atakhan = match.ObjectiveEvents.Count(o => o.Kind is "ATAKHAN" && o.ByMyTeam == mine),
    };

    return Results.Ok(new
    {
        Summary = MatchListItem(match, hasReplay: replays.PathFor(match.Id) is not null, hideLp: acct.Current.HideLp),
        match.RanksAtGameTime,
        MySide = match.Participants.FirstOrDefault(p => p.IsMe)?.TeamId == 100 ? "Blue" : "Red",
        TeamObjectives = new { Ally = TeamObjectives(true), Enemy = TeamObjectives(false) },
        SkillOrder = match.SkillOrder is { Length: > 0 } ? match.SkillOrder.Split(',').Select(int.Parse).ToArray() : [],
        Charm = MatchMetricRows.Charm(match, match.Participants.FirstOrDefault(p => p.IsMe)?.Spell3Casts) is { } charm
            ? new { charm.Casts, charm.Landed }
            : null,
        Laning = new
        {
            match.CsAt10, match.CsAt15,
            match.LaneGoldDiff10, match.LaneXpDiff10, match.LaneCsDiff10,
            match.LaneGoldDiff15, match.LaneXpDiff15, match.LaneCsDiff15,
            match.FirstToLevel2,
            Checkpoints = match.LaneDiffsJson is { Length: > 0 }
                ? System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(match.LaneDiffsJson)
                : (object?)null,
        },
        Wards = new { match.WardsPlaced, match.WardsKilled, match.ControlWards },
        Macro = new
        {
            match.AvgUnspentGold, match.MaxUnspentGold,
            match.FirstWardSec, match.FirstControlWardSec, match.WardsFirst10,
            match.Level6LeadSec, match.Level11LeadSec, match.Level16LeadSec,
            match.FriendlyEpicObjectives, match.ObjectivesPresentFor,
        },
        Participants = match.Participants.Select(p => new
        {
            p.ParticipantId, p.RiotId, p.Champion, p.Position, p.TeamId, p.IsMe, p.IsAlly, p.Win,
            p.Kills, p.Deaths, p.Assists, p.Cs, p.Gold, p.DamageToChampions, p.VisionScore, p.ChampLevel,
            Tier = acct.Current.HideLp ? null : p.Tier,
            Division = acct.Current.HideLp ? null : p.Division,
            Lp = acct.Current.HideLp ? null : p.Lp,
            SeasonWins = acct.Current.HideLp ? null : p.SeasonWins,
            SeasonLosses = acct.Current.HideLp ? null : p.SeasonLosses,
            RankValue = acct.Current.HideLp ? null : p.RankValue,
            RankQueue = acct.Current.HideLp ? null : p.RankQueue,
            RankLabel = acct.Current.HideLp || p.Tier is null ? null : $"{p.Tier} {p.Division} {p.Lp} LP",
            WinratePct = !acct.Current.HideLp && p is { SeasonWins: int w, SeasonLosses: int l } && w + l > 0 ? Math.Round(100.0 * w / (w + l), 1) : (double?)null,
            p.Summoner1Id, p.Summoner2Id, p.PrimaryStyleId, p.SubStyleId, p.KeystoneId, p.Items,
            p.SkillshotsHit, p.SkillshotsDodged, p.SkillshotDodgesLateWindow, p.KillParticipation,
            p.PerksJson, p.PingsJson,
            p.Spell1Casts, p.Spell2Casts, p.Spell3Casts, p.Spell4Casts, p.Summoner1Casts, p.Summoner2Casts,
        }),
        Deaths = match.DeathEvents.Select(d => new
        {
            d.TimeSec, GameTime = $"{d.TimeSec / 60:00}:{d.TimeSec % 60:00}",
            d.X, d.Y, d.KilledBy, d.AssistedBy, d.DamageFrom, d.EnemiesOnYou,
            d.Bounty, d.Shutdown, d.MyLevel, d.MyTotalGold, d.MyCs,
            d.EnemiesNearDeath, d.AlliesNearDeath, d.NearestAllyDist,
            d.TotalDamageReceived, d.DamageInstanceCount, d.TopSource, d.TopSourceShare,
            d.SecondsAfterObjective, d.ObjectiveBefore, d.Zone,
            d.FollowTeammate, d.FollowTeammateRole, d.FollowTeammateCaughtBy, d.FollowSecondsAfter,
            d.FollowDistance, d.FollowAlliesDownBefore, d.FollowPureLoss, d.FollowTeamGoldDiff,
            DamageInstances = d.DamageInstances.Select(i => new { i.Source, i.SpellName, i.Physical, i.Magic, i.TrueDamage, i.Total }),
        }),
        Kills = myKills.Select(k => new
        {
            k.TimeSec, GameTime = $"{k.TimeSec / 60:00}:{k.TimeSec % 60:00}",
            Victim = champByPid.GetValueOrDefault(k.VictimParticipantId),
        }),
        // The analyzer's fight clusters (duel/skirmish/teamfight, either
        // team's, participated or not) - the VOD card marks them as jump
        // points so fights the player never touched are still reviewable.
        Fights = match.FightsJson is { Length: > 0 }
            ? System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(match.FightsJson)
            : (object?)null,
        Objectives = match.ObjectiveEvents.Select(o => new
        {
            o.TimeSec, GameTime = $"{o.TimeSec / 60:00}:{o.TimeSec % 60:00}",
            o.Kind, o.SubKind, o.ByMyTeam,
            Killer = champByPid.GetValueOrDefault(o.KillerParticipantId),
        }),
        ItemEvents = match.ItemEvents.Select(i => new { i.TimeSec, i.Kind, i.ItemId }),
    });
}).CacheOutput(PublicReadCache);

// Collapse-focused death analytics over the recent ranked games with timelines.
// Deliberately centred on collapse count and contest quality, not KDA cosmetics.
read.MapGet("/analytics/summary", async (LeagueDbContext db, int lastN = 20, CancellationToken ct = default) =>
    Results.Ok(await Reports.AnalyticsSummaryAsync(db, lastN, ct)));

// Per-player cumulative curves from the raw timeline (gold/cs/damage/xp).
read.MapGet("/matches/{id}/series", async (string id, TimelineSeriesService series, CancellationToken ct) =>
    await series.GetAsync(id, ct) is { } result ? Results.Ok(result) : Results.NoContent());

// The map replay's data (positions per frame, kill and objective ledgers).
read.MapGet("/matches/{id}/track", async (string id, MatchTrackService track, CancellationToken ct) =>
    await track.GetAsync(id, ct) is { } result ? Results.Ok(result) : Results.NoContent());

// The Lens: coaching scores for the recent window vs the player's own history,
// optionally scoped to one role (TOP/JUNGLE/MIDDLE/BOTTOM/UTILITY).
read.MapGet("/lens", async (LensService lens, int window = 20, int? days = null, string? role = null, CancellationToken ct = default) =>
    await lens.GetAsync(window, days, role, ct) is { } result ? Results.Ok(result) : Results.NoContent()).CacheOutput(PublicReadCache);

// Ladder percentiles (Challenges-V1) - how the player ranks vs everyone, the
// external benchmark the wins-vs-losses analysis can't provide.
read.MapGet("/challenges/percentiles", async (ChallengesBenchmarkService svc, CancellationToken ct) =>
    await svc.GetAsync(ct) is { } result ? Results.Ok(result) : Results.NoContent()).CacheOutput(PublicReadCache);

// The Fundamentals ladder: curriculum skills pinned to rank tiers, each scored
// by self-percentile and anchored on Riot's own challenge levels where mapped.
read.MapGet("/fundamentals", async (FundamentalsService svc, int window = 20, int? days = null, string? role = null, CancellationToken ct = default) =>
    await svc.GetAsync(window, days, role, ct) is { } result ? Results.Ok(result) : Results.NoContent()).CacheOutput(PublicReadCache);

// The three questions, answered per game and blind to the result: out-dueled
// my lane / fights bought the map / stepped with the enemy accounted for.
read.MapGet("/matches/{id}/review", async (string id, ReviewService svc, CancellationToken ct) =>
    await svc.GetAsync(id, ct) is { } result ? Results.Ok(result) : Results.NoContent()).CacheOutput(PublicReadCache);

// The between-games review: the moments the player was in, as replay
// timestamps, for the agent to drive the game client through.
read.MapGet("/matches/{id}/reel", async (string id, ReviewReelService svc, CancellationToken ct) =>
    await svc.GetAsync(id, ct) is { } reel ? Results.Ok(reel) : Results.NotFound());

// Per-champion gameplans: reference points, and how each game measured up.
read.MapGet("/gameplans", (GameplanService svc) => Results.Ok(svc.List()));
read.MapGet("/gameplans/rules/defaults", () => Results.Ok(GameplanRules.Defaults));
owner.MapGet("/gameplans/export", (GameplanService svc) =>
    Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(svc.Export(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }),
        "application/json", $"gameplans-{DateTime.UtcNow:yyyyMMdd-HHmm}.json"));
owner.MapPost("/gameplans/import", (GameplanBundle bundle, GameplanService svc) => Results.Ok(svc.Import(bundle)));
read.MapGet("/gameplans/{champion}", (string champion, GameplanService svc) =>
    svc.Get(champion) is { } plan ? Results.Ok(plan) : Results.NotFound());
owner.MapPut("/gameplans/{champion}", (string champion, GameplanSaveRequest request, GameplanService svc) =>
{
    var (plan, error) = svc.Save(champion, request.Points);
    return error is null ? Results.Ok(plan) : Results.BadRequest(new { error });
});
owner.MapDelete("/gameplans/{champion}", (string champion, GameplanService svc) =>
    svc.Delete(champion) ? Results.NoContent() : Results.NotFound());
read.MapGet("/gameplans/{champion}/adherence", async (string champion, GameplanService svc, int last = 20, CancellationToken ct = default) =>
    await svc.AdherenceAsync(champion, last, ct) is { } result ? Results.Ok(result) : Results.NotFound());
read.MapGet("/matches/{id}/gameplan", async (string id, GameplanService svc, CancellationToken ct) =>
    await svc.EvaluateAsync(id, ct) is { } result ? Results.Ok(result) : Results.NoContent());

// Verdict triples for a page of matches (the list rows' process chips).
read.MapGet("/reviews", async (string ids, ReviewService svc, CancellationToken ct) =>
    Results.Ok(await svc.VerdictsAsync(
        ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(100).ToArray(), ct))).CacheOutput(PublicReadCache);

// The dashboard aggregate: coach-style stats over recent ranked games.
// lastGames takes precedence over days; neither = whole history.
read.MapGet("/stats", async (AccountContext acct, LeagueDbContext db, int? days, int? lastGames, bool season = false, CancellationToken ct = default) =>
    Results.Ok(await Reports.StatsAsync(db, days, lastGames, acct.Current.HideLp, ct, season)));
owner.MapPost("/ranks/backfill", (AccountScopes scopes, AccountContext acct, JobStatusService jobs, int days = 7) =>
{
    if (!jobs.TryStart("rank-backfill")) return Results.Conflict(jobs.Snapshot());
    _ = Task.Run(async () =>
    {
        using var scope = scopes.Create(acct.Current);
        try
        {
            await scope.ServiceProvider.GetRequiredService<HistorySyncService>().BackfillRanksAsync(days, CancellationToken.None);
        }
        catch
        {
            // Already logged and surfaced via job status.
        }
    });
    return Results.Accepted($"/api/a/{acct.UrlSegment}/jobs/status", jobs.Snapshot());
}).CacheOutput(PublicReadCache);

owner.MapPost("/analytics/reprocess", (AccountScopes scopes, AccountContext acct, JobStatusService jobs) =>
{
    if (!jobs.TryStart("reprocess")) return Results.Conflict(jobs.Snapshot());
    _ = Task.Run(async () =>
    {
        using var scope = scopes.Create(acct.Current);
        try
        {
            await scope.ServiceProvider.GetRequiredService<AnalyticsReprocessService>().ReprocessAsync(CancellationToken.None);
        }
        catch
        {
            // Already logged and surfaced via job status.
        }
    });
    return Results.Accepted($"/api/a/{acct.UrlSegment}/jobs/status", jobs.Snapshot());
});

// --- Stop-loss ------------------------------------------------------------------
// Evidence for the tilt guard: how the NEXT ranked game historically went after
// N straight same-session losses (a session chains games ending <3h apart),
// plus the current tail streak. Winrate-only - no LP, so it works on every
// instance and doesn't need attribution.
read.MapGet("/stoploss", async (LeagueDbContext db, CancellationToken ct) =>
{
    var games = await db.Matches.AsNoTracking()
        .Where(m => m.IsRanked && m.DurationSec >= 300)
        .OrderBy(m => m.GameEndUtc)
        .Select(m => new { m.GameEndUtc, m.Win })
        .ToListAsync(ct);

    const double sessionGapMin = 180;
    var total = new int[4];   // index = losses immediately before the game, capped at 3+
    var wins = new int[4];
    var streak = 0;
    DateTime? prevEnd = null;
    foreach (var g in games)
    {
        if (prevEnd is { } p && (g.GameEndUtc - p).TotalMinutes > sessionGapMin) streak = 0;
        var idx = Math.Min(streak, 3);
        total[idx]++;
        if (g.Win) wins[idx]++;
        streak = g.Win ? 0 : streak + 1;
        prevEnd = g.GameEndUtc;
    }

    var minutesSince = prevEnd is { } last ? (int?)Math.Round((DateTime.UtcNow - last).TotalMinutes) : null;
    return Results.Ok(new
    {
        Streak = streak,
        LastGameEndUtc = prevEnd,
        MinutesSinceLastGame = minutesSince,
        SessionActive = minutesSince is { } m && m <= sessionGapMin,
        NextGame = Enumerable.Range(0, 4).Select(i => new
        {
            AfterLosses = i,
            Games = total[i],
            WinRate = total[i] > 0 ? (double?)Math.Round(100.0 * wins[i] / total[i]) : null,
        }).ToList(),
    });
});

// --- LP -------------------------------------------------------------------------

read.MapGet("/lp/history", async (AccountContext acct, LeagueDbContext db, string? queue, CancellationToken ct) =>
{
    if (acct.Current.HideLp) return Results.Ok(Array.Empty<object>());
    var query = db.LpSnapshots.AsNoTracking();
    if (queue is not null) query = query.Where(s => s.Queue == queue);
    var rows = await query.OrderBy(s => s.TimestampUtc).ToListAsync(ct);
    return Results.Ok(rows.Select(s => new
    {
        s.TimestampUtc, s.Queue, s.Tier, s.Division, s.Lp, s.Wins, s.Losses, s.RankValue,
        Label = $"{s.Tier} {s.Division} {s.Lp} LP",
    }));
});

read.MapGet("/lp/per-game", async (AccountContext acct, LeagueDbContext db, CancellationToken ct) =>
{
    var rows = await db.Matches.AsNoTracking()
        .Where(m => m.IsRanked)
        .OrderByDescending(m => m.GameEndUtc)
        .Take(200)
        .ToListAsync(ct);
    return Results.Ok(rows.Select(m => new
    {
        m.Id, m.GameEndUtc, m.QueueName, m.Champion, m.Position, m.Win,
        Kda = $"{m.Kills}/{m.Deaths}/{m.Assists}",
        LpBefore = acct.Current.HideLp ? null : m.LpBefore,
        LpAfter = acct.Current.HideLp ? null : m.LpAfter,
        LpChange = acct.Current.HideLp ? null : m.LpChange,
    }));
});

// --- Background jobs: history backfill + import of the PowerShell exports --------

owner.MapPost("/sync/history", (AccountScopes scopes, AccountContext acct, JobStatusService jobs,
    int rankedTarget = 0, int maxMatches = 0, bool timeline = true, bool ranks = true) =>
{
    if (!jobs.TryStart("history-sync")) return Results.Conflict(jobs.Snapshot());
    _ = Task.Run(async () =>
    {
        using var scope = scopes.Create(acct.Current);
        try
        {
            await scope.ServiceProvider.GetRequiredService<HistorySyncService>()
                .SyncAsync(rankedTarget, maxMatches, timeline, ranks, CancellationToken.None);
        }
        catch
        {
            // Already logged and surfaced via job status.
        }
    });
    return Results.Accepted($"/api/a/{acct.UrlSegment}/jobs/status", jobs.Snapshot());
});

owner.MapPost("/import", (string path, AccountScopes scopes, AccountContext acct, JobStatusService jobs, IWebHostEnvironment env) =>
{
    // The folder must sit under this account's data folder or the deployment's
    // import mount: an arbitrary server path was a directory read and an
    // existence oracle (audit T-B6).
    var full = Path.GetFullPath(path);
    var allowedRoots = new[] { Path.GetFullPath(acct.DataDir), Path.GetFullPath("/imports"), Path.GetFullPath(Path.Combine(env.ContentRootPath, "../../imports")) };
    if (!allowedRoots.Any(root => full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || full.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)))
    {
        return Results.BadRequest(new { error = "Import folders must be inside this account's data folder or the /imports mount" });
    }
    if (!Directory.Exists(full)) return Results.BadRequest(new { error = $"Folder not found: {path}" });
    path = full;
    if (!jobs.TryStart("import")) return Results.Conflict(jobs.Snapshot());
    _ = Task.Run(async () =>
    {
        using var scope = scopes.Create(acct.Current);
        try
        {
            await scope.ServiceProvider.GetRequiredService<ImportService>().ImportFolderAsync(path, CancellationToken.None);
        }
        catch
        {
            // Already logged and surfaced via job status.
        }
    });
    return Results.Accepted($"/api/a/{acct.UrlSegment}/jobs/status", jobs.Snapshot());
});

owner.MapGet("/jobs/status", (JobStatusService jobs) => Results.Ok(jobs.Snapshot()));

// --- Exports (PowerShell-tooling-compatible CSV shapes + an everything-bundle) --

owner.MapGet("/export/matches.csv", async (AccountContext acct, LeagueDbContext db, ReviewService reviews, CancellationToken ct) =>
    CsvFile("matches-summary.csv", await Reports.MatchesCsvAsync(db, reviews, acct.Current.HideLp, ct)));

owner.MapGet("/export/deaths.csv", async (LeagueDbContext db, CancellationToken ct) =>
    CsvFile("deaths.csv", await Reports.DeathsCsvAsync(db, ct)));

owner.MapGet("/export/ranks.csv", async (AccountContext acct, LeagueDbContext db, CancellationToken ct) =>
    CsvFile("ranks.csv", await Reports.RanksCsvAsync(db, acct.Current.HideLp, ct)));

owner.MapGet("/export/lp-history.csv", async (AccountContext acct, LeagueDbContext db, CancellationToken ct) =>
    CsvFile("lp-history.csv", await Reports.LpHistoryCsvAsync(db, acct.Current.HideLp, ct)));

owner.MapGet("/export/challenges.csv", async (LeagueDbContext db, CancellationToken ct) =>
    CsvFile("challenges.csv", await Reports.ChallengesCsvAsync(db, ct)));

owner.MapGet("/export/lane-checkpoints.csv", async (LeagueDbContext db, CancellationToken ct) =>
    CsvFile("lane-checkpoints.csv", await Reports.LaneCheckpointsCsvAsync(db, ct)));

owner.MapGet("/export/objectives.csv", async (LeagueDbContext db, CancellationToken ct) =>
    CsvFile("objectives.csv", await Reports.ObjectivesCsvAsync(db, ct)));

// Everything in one download: every CSV the screens are built from, plus the
// dashboard aggregate over all games as machine-readable JSON.
owner.MapGet("/export/all.zip", async (AccountContext acct, LeagueDbContext db, ReviewService reviews, LpService lp, TrackedPlayerService player, GameplanService gameplans, CancellationToken ct) =>
{
    var summary = new
    {
        player.RiotId,
        ExportedAtUtc = DateTime.UtcNow,
        Matches = await db.Matches.CountAsync(ct),
        Deaths = await db.Deaths.CountAsync(ct),
        Patches = await Reports.PatchesAsync(db, ct),
        Ranks = new[] { await lp.GetLatestAsync("Solo/Duo", ct), await lp.GetLatestAsync("Flex", ct) }
            .Where(s => s is not null && !acct.Current.HideLp)
            .Select(s => new { s!.Queue, s.Tier, s.Division, s.Lp, s.Wins, s.Losses }),
        Files = new[]
        {
            "matches-summary.csv - one row per game, all headline + laning + macro columns",
            "challenges.csv - Riot's full per-game challenges block (strengths & weaknesses source)",
            "lane-checkpoints.csv - gold/xp/cs/level diff + item race at 10/15/20/25",
            "ranks.csv - all 10 participants per game: score, rank, loadout",
            "deaths.csv - every death: collapse, follow-in, damage, objective context",
            "objectives.csv - objective timeline per game",
            "lp-history.csv - LP snapshots over time",
            "gameplans.json - every champion's reference points (paste into Gameplans > Import to restore)",
            "dashboard.json - the full dashboard aggregate over all ranked games",
        },
    };
    // The dashboard's computed views (overall, lane state, strengths/weaknesses,
    // champion/role splits, follow-in) over the entire ranked history.
    var dashboard = await Reports.StatsAsync(db, days: null, lastGames: null, acct.Current.HideLp, ct);

    using var ms = new MemoryStream();
    using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
    {
        async Task AddAsync(string name, string content)
        {
            await using var entry = zip.CreateEntry(name).Open();
            await entry.WriteAsync(Encoding.UTF8.GetBytes(content), ct);
        }
        var jsonOpts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        await AddAsync("matches-summary.csv", await Reports.MatchesCsvAsync(db, reviews, acct.Current.HideLp, ct));
        await AddAsync("challenges.csv", await Reports.ChallengesCsvAsync(db, ct));
        await AddAsync("lane-checkpoints.csv", await Reports.LaneCheckpointsCsvAsync(db, ct));
        await AddAsync("ranks.csv", await Reports.RanksCsvAsync(db, acct.Current.HideLp, ct));
        await AddAsync("deaths.csv", await Reports.DeathsCsvAsync(db, ct));
        await AddAsync("objectives.csv", await Reports.ObjectivesCsvAsync(db, ct));
        await AddAsync("lp-history.csv", await Reports.LpHistoryCsvAsync(db, acct.Current.HideLp, ct));
        await AddAsync("gameplans.json", System.Text.Json.JsonSerializer.Serialize(gameplans.Export(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
        await AddAsync("dashboard.json", System.Text.Json.JsonSerializer.Serialize(dashboard, jsonOpts));
        await AddAsync("summary.json", System.Text.Json.JsonSerializer.Serialize(summary, jsonOpts));
    }
    return Results.File(ms.ToArray(), "application/zip", $"leaguetracker-export-{DateTime.UtcNow:yyyyMMdd-HHmm}.zip");
});
}


static object MatchListItem(Match m, string? items = null, int? summoner1Id = null, int? summoner2Id = null, bool hasReplay = false,
    string? myCompanion = null, string? enemyCompanion = null, string? companionRole = null, bool hideLp = false) => new
{
    Items = items,
    Summoner1Id = summoner1Id,
    Summoner2Id = summoner2Id,
    HasReplay = hasReplay,
    MyCompanion = myCompanion,
    EnemyCompanion = enemyCompanion,
    CompanionRole = companionRole,
    m.Id, m.QueueId, m.QueueName, m.IsRanked, m.GameMode,
    Patch = string.Join('.', m.GameVersion.Split('.').Take(2)),
    Date = m.GameCreationUtc, m.GameEndUtc,
    DurationMin = Math.Round(m.DurationSec / 60, 1),
    m.Champion, m.Position, m.Win, m.Kills, m.Deaths, m.Assists,
    Kda = m.Deaths == 0 ? (m.Kills + m.Assists > 0 ? "Perfect" : "0") : Math.Round((m.Kills + m.Assists) / (double)m.Deaths, 2).ToString(),
    m.Cs, m.Gold, m.DamageToChampions, m.VisionScore, m.ChampLevel, m.HasTimeline,
    AvgAllyRank = !hideLp && m.AvgAllyRankValue is { } ally ? RankMath.ToLabel(ally) : null,
    AvgEnemyRank = !hideLp && m.AvgEnemyRankValue is { } enemy ? RankMath.ToLabel(enemy) : null,
    RankGapLp = !hideLp && m is { AvgAllyRankValue: { } a, AvgEnemyRankValue: { } e } ? (int?)Math.Round(e - a) : null,
    AllyRanksKnown = hideLp ? 0 : m.AllyRanksKnown,
    EnemyRanksKnown = hideLp ? 0 : m.EnemyRanksKnown,
    m.RanksAtGameTime,
    LpChange = hideLp ? null : m.LpChange,
    LpBefore = hideLp ? null : m.LpBefore,
    LpAfter = hideLp ? null : m.LpAfter,
    m.TimeInEnemyHalfPct, m.AvgNearestAllyDist,
    m.SkillshotsHit, m.SkillshotsDodged,
    m.OpponentChampion, m.EnemyJungler, m.AllyJungler, m.CsAt10, m.LaneGoldDiff10, m.KillParticipation, m.SoloKills,
    IsRemake = m.DurationSec < 300,
    // A remake gets an LP delta only when Riot's win/loss counter moved for it,
    // i.e. Riot booked it as a result. Such remakes count in the W/L tallies.
    RemakeCounted = m.DurationSec < 300 && m.LpChange != null,
};

static IResult CsvFile(string fileName, string csv) =>
    Results.File(Encoding.UTF8.GetBytes(csv), "text/csv", fileName);

// OwnerUserId is admin-only and null otherwise; the serializer drops nulls
// so a visitor never sees the property at all.
public sealed record AccountView(
    string Id, string Slug, string Label, string RiotId, string GameName, string TagLine, bool HideLp, string Platform,
    string Region, string Path, bool FromConfig, bool Owned, bool Mine, bool MediaPublic, bool Available,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OwnerUserId);

public sealed record AddAccountRequest(string RiotId, string Region, string? DisplayName);

public sealed record AccountSettingsRequest(bool? MediaPublic, bool? HideLp, string? DisplayName);

public sealed record EnrollRequest(string Key, string? Name, string? Machine, string? Code);

public sealed record GameplanSaveRequest(List<ReferencePointInput>? Points);
