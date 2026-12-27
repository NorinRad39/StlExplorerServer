using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;

namespace StlExplorerClient
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("AtkinsonHyperlegibleNext-Regular.ttf", "TexteRegular");
                    fonts.AddFont("AtkinsonHyperlegibleNext-Bold.ttf", "TexteBold");
                    fonts.AddFont("BricolageGrotesque-Bold.ttf", "TitreBold");
                });

#if WINDOWS
            // La fenêtre reprend la place laissée à la fermeture, dans la zone utile de l'écran.
            builder.ConfigureLifecycleEvents(evenements =>
                evenements.AddWindows(windows =>
                    windows.OnWindowCreated(WinUI.GeometrieFenetre.Suivre)));
#endif

#if DEBUG
    		builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}
