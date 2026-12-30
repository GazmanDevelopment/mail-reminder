using MailReminder.Core;
using MailReminder.Infrastructure;
using MailReminder.Worker;

var builder = Host.CreateApplicationBuilder(args);
// Optional, gitignored overrides for running the worker on a dev machine. Absent in the container.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

builder.Services.AddMailReminderCore(builder.Configuration);
builder.Services.AddOllamaExtractor();
builder.Services.AddMailReminderInfrastructure();
builder.Services.AddHostedService<PollingService>();

builder.Build().Run();
return Environment.ExitCode;
