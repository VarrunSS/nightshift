// Nightshift.Api: the webhook listener, the dashboard listener and its guard (docs/design.md, "Intake").
// It holds the webhook secret and the dashboard token. It never holds a GitHub token, the gate key or Docker access.
var app = Nightshift.Api.ApiHost.Build(args);
app.Run();
