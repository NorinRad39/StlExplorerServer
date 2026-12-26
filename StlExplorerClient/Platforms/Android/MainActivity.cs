using Android.App;
using Android.Content.PM;
using Android.OS;

namespace StlExplorerClient.Platforms.Android
{
    [Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        /// <summary>
        /// Réapplique le mode immersif quand la fenêtre reprend le focus.
        /// </summary>
        /// <param name="hasFocus">Vrai si la fenêtre a le focus.</param>
        public override void OnWindowFocusChanged(bool hasFocus)
        {
            base.OnWindowFocusChanged(hasFocus);
            if (hasFocus) StlExplorerClient.Services.PleinEcranService.Reappliquer();
        }

        /// <summary>
        /// Quitte le mode plein écran avant la destruction de l'activité.
        /// </summary>
        protected override void OnDestroy()
        {
            StlExplorerClient.Services.PleinEcranService.Desactiver();
            base.OnDestroy();
        }
    }
}
