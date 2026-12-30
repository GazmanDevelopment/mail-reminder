using MailReminder.Core;
using MailReminder.Infrastructure;
using MailReminder.Infrastructure.Logging;
using MailReminder.Web;
using Serilog;
using MailReminder.Worker;

var builder = Host.CreateApplicationBuilder(args);
// Optional, gitignored overrides for running the worker on a dev machine. Absent in the container.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

// One JSON object per line on the console (Logging:Format "text" for a person at a terminal). Levels come from Logging:LogLevel.
builder.Logging.ClearProviders();
builder.Services.AddSerilog(LogSetup.Create(builder.Configuration), dispose: true);

builder.Services.AddMailReminderCore(builder.Configuration);
builder.Services.AddOllamaExtractor();
builder.Services.AddMailReminderInfrastructure();
builder.Services.AddHostedService<PollingService>();
builder.Services.AddMailReminderWeb();   // after polling, which creates and migrates the database; does nothing unless Web.Enabled

builder.Build().Run();
return Environment.ExitCode;
