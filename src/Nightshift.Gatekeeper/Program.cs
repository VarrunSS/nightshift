// Nightshift.Gatekeeper: placeholder until its slice lands (see docs/design.md, "What is not built").
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/livez", () => Results.Ok());

app.Run();
