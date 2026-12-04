using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Git;
using Nightshift.Gatekeeper.Publishing;
using Nightshift.Gatekeeper.Scanning;

// Nightshift.Gatekeeper: the only holder of the GitHub write token. It verifies a bundle itself and
// opens a draft PR (ADR 0003). It has no merge, close or force code.
var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddOptions<GatekeeperOptions>()
    .Bind(builder.Configuration.GetSection("Gatekeeper"))
    .PostConfigure<IConfiguration>((options, config) =>
    {
        options.GateKey = config["NIGHTSHIFT_GATE_KEY"] ?? options.GateKey;
        options.WriteToken = config["NIGHTSHIFT_GITHUB_WRITE_TOKEN"] ?? options.WriteToken;
        // A flat list for the compose stack, which cannot easily set an indexed array: "owner/name,owner/other".
        foreach (var repo in (config["NIGHTSHIFT_ALLOWED_REPOS"] ?? string.Empty).Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!options.IsRepoAllowed(repo))
            {
                options.AllowedRepos.Add(repo);
            }
        }
    })
    .Validate(options => !string.IsNullOrWhiteSpace(options.GateKey), "NIGHTSHIFT_GATE_KEY is not set; the Gatekeeper will not start without its key")
    .Validate(options => options.MaxBundleBytes > 0 && options.MaxResultBytes > 0, "the size limits must be positive")
    .ValidateOnStart();
builder.Services.AddOptions<GatekeeperOptions>()
    .Validate<IHostEnvironment>(
        (options, env) => env.IsDevelopment() || !string.IsNullOrWhiteSpace(options.WriteToken),
        "NIGHTSHIFT_GITHUB_WRITE_TOKEN is not set (it may be absent only in Development)");

builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<GatekeeperOptions>>().Value);
builder.Services.AddSingleton<SafeGit>();
builder.Services.AddSingleton<IRemoteUrls, ConfiguredRemoteUrls>();
builder.Services.AddSingleton<ISecretScanner, GitleaksScanner>();
builder.Services.AddSingleton<IGitleaksProbe, ProcessGitleaksProbe>();
builder.Services.AddHostedService<GatekeeperStartupCheck>();
builder.Services.AddSingleton<IVerdictStore>(sp =>
{
    var dataDir = sp.GetRequiredService<GatekeeperOptions>().DataDir;
    return string.IsNullOrWhiteSpace(dataDir)
        ? new InMemoryVerdictStore()
        : new FileVerdictStore(Path.Combine(dataDir, "verdicts"));
});
builder.Services.AddSingleton<IPullRequests>(sp =>
{
    var token = sp.GetRequiredService<GatekeeperOptions>().WriteToken;
    return string.IsNullOrEmpty(token) ? new NoTokenPullRequests() : new OctokitPullRequests(token);
});
builder.Services.AddSingleton<BundleVerifier>();
builder.Services.AddSingleton<Publisher>();
builder.Services.AddSingleton<GatekeeperService>();

// Size limits: the request body is the bundle, the result and a little metadata and framing.
var maxBundle = builder.Configuration.GetValue("Gatekeeper:MaxBundleBytes", GatekeeperOptions.DefaultMaxBundleBytes);
var maxResult = builder.Configuration.GetValue("Gatekeeper:MaxResultBytes", GatekeeperOptions.DefaultMaxResultBytes);
var maxBody = (long)maxBundle + maxResult + GatekeeperOptions.DefaultMaxMetadataBytes + (64 * 1024);
builder.Services.Configure<KestrelServerOptions>(kestrel => kestrel.Limits.MaxRequestBodySize = maxBody);
builder.Services.Configure<FormOptions>(form =>
{
    form.MultipartBodyLengthLimit = maxBody;
    form.ValueLengthLimit = GatekeeperOptions.DefaultMaxMetadataBytes;
    form.MultipartHeadersLengthLimit = 16 * 1024;
    form.MultipartBoundaryLengthLimit = 128;
});

if (builder.Configuration["urls"] is null && builder.Configuration["ASPNETCORE_URLS"] is null)
{
    builder.WebHost.UseUrls(builder.Configuration["Gatekeeper:Urls"] ?? new GatekeeperOptions().Urls);
}

var app = builder.Build();
app.MapGatekeeper();
app.Run();
