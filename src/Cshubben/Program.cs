using Cshubben;
using Cshubben.Services;
using Cshubben.Ui;
using Cshubben.Ui.Pages;
using Microsoft.UI.Reactor;

// Velopack must run first: it handles install/update/uninstall hooks and may exit the process.
Velopack.VelopackApp.Build().Run();

var cmdArgs = Environment.GetCommandLineArgs();
AppOptions.Parse(cmdArgs);

// One app per data folder: a second start shows the first one's window and ends. Demo (screenshots) and smoke runs save
// nothing, so they may run beside the real app. An autostart launch stays quiet instead of raising the window.
SingleInstance? instance = null;
if (!AppOptions.Demo && !AppOptions.Smoke)
{
    var background = Cshubben.Core.Features.Notifications.AutostartCommand.IsBackgroundLaunch(cmdArgs);
    instance = SingleInstance.Acquire(
        SingleInstance.KeyFor(Cshubben.Core.Features.Notes.AppPaths.DataDirectory), askToShow: !background, TimeSpan.FromSeconds(3));
    if (instance is null) return;
}

UpdatesHost.Initialize(AppOptions.Demo || AppOptions.Smoke);
var services = AppServices.Initialize(AppOptions.Demo);
CrashReporting.Install(services);
if (AppOptions.Smoke)
{
    // Headless: read-only checks, report to <data folder>/smoke-report.txt, then exit. No window, no writes to GitHub or Linear.
    SmokeMode.Run(services);
    return;
}

IntegrationWiring.Apply(services);
NotesPage.OpenPath = path => Shell.OpenPath(path);
NotificationsHub.Initialize(AppOptions.Demo, Cshubben.Core.Features.Notes.AppPaths.DataDirectory, cmdArgs);
if (!AppOptions.Demo)
    NotesPage.Store = new Cshubben.Core.Features.Notes.FileNoteStore(services.NotesFolder);
else if (AppOptions.StartPage == Page.Notes)
    NotesPage.InitialSelection = AppOptions.SelectedPr;
instance?.ListenForShow(TrayController.ShowMainWindow);
ReactorApp.Run<AppRoot>("Cshubben", width: 1440, height: 900);
instance?.Dispose();
