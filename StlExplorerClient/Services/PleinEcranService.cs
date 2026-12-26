namespace StlExplorerClient.Services
{
    /// <summary>
    /// Bascule la fenêtre de l'application en plein écran, sur Windows et Android.
    /// </summary>
    public static class PleinEcranService
    {
#if WINDOWS
        private static Microsoft.UI.Windowing.AppWindowPresenter? _presentateurAvant;
        private static bool _etaitAgrandie;
#endif
#if ANDROID
        private static RetourPleinEcran? _retour;
        private static Android.Views.LayoutInDisplayCutoutMode _decoupeAvant;
#endif

        /// <summary>
        /// Passe en plein écran. Sur Android, le bouton Retour appelle <paramref name="demandeSortie"/>.
        /// </summary>
        /// <param name="demandeSortie">Action exécutée quand le système demande à sortir.</param>
        public static void Activer(Action demandeSortie)
        {
#if WINDOWS
            if (Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView
                is not Microsoft.UI.Xaml.Window fenetre) return;

            _presentateurAvant = fenetre.AppWindow.Presenter;
            _etaitAgrandie = _presentateurAvant is Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized };
            fenetre.AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
#elif ANDROID
            if (Platform.CurrentActivity is not AndroidX.Activity.ComponentActivity activite) return;

            _retour = new RetourPleinEcran(demandeSortie);
            activite.OnBackPressedDispatcher.AddCallback(activite, _retour);

            if (OperatingSystem.IsAndroidVersionAtLeast(28) && activite.Window?.Attributes is { } attributs)
            {
                _decoupeAvant = attributs.LayoutInDisplayCutoutMode;
                attributs.LayoutInDisplayCutoutMode = Android.Views.LayoutInDisplayCutoutMode.ShortEdges;
                activite.Window.Attributes = attributs;
            }

            BasculerBarres(false);
#endif
        }

        /// <summary>
        /// Rétablit la fenêtre dans l'état où elle était avant le plein écran.
        /// </summary>
        public static void Desactiver()
        {
#if WINDOWS
            if (_presentateurAvant == null) return;
            if (Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView
                is not Microsoft.UI.Xaml.Window fenetre) return;

            fenetre.AppWindow.SetPresenter(_presentateurAvant);
            if (_etaitAgrandie && _presentateurAvant is Microsoft.UI.Windowing.OverlappedPresenter recouvrant)
                recouvrant.Maximize();
            _presentateurAvant = null;
#elif ANDROID
            if (_retour == null) return;
            _retour.Remove();
            _retour = null;

            var fenetre = Platform.CurrentActivity?.Window;
            if (OperatingSystem.IsAndroidVersionAtLeast(28) && fenetre?.Attributes is { } attributs)
            {
                attributs.LayoutInDisplayCutoutMode = _decoupeAvant;
                fenetre.Attributes = attributs;
            }

            BasculerBarres(true);
#endif
        }

#if ANDROID
        /// <summary>
        /// Masque de nouveau les barres système après une perte puis un retour du focus.
        /// </summary>
        public static void Reappliquer()
        {
            if (_retour != null) BasculerBarres(false);
        }

        /// <summary>
        /// Affiche ou masque les barres système (mode immersif).
        /// </summary>
        /// <param name="visibles">Vrai pour les afficher.</param>
        private static void BasculerBarres(bool visibles)
        {
            var fenetre = Platform.CurrentActivity?.Window;
            if (fenetre == null) return;
            var controleur = AndroidX.Core.View.WindowCompat.GetInsetsController(fenetre, fenetre.DecorView);
            if (controleur == null) return;

            if (visibles)
            {
                controleur.Show(AndroidX.Core.View.WindowInsetsCompat.Type.SystemBars());
                return;
            }

            controleur.SystemBarsBehavior =
                AndroidX.Core.View.WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
            controleur.Hide(AndroidX.Core.View.WindowInsetsCompat.Type.SystemBars());
        }

        /// <summary>
        /// Intercepte le bouton Retour tant que le plein écran est actif.
        /// </summary>
        private sealed class RetourPleinEcran : AndroidX.Activity.OnBackPressedCallback
        {
            private readonly Action _action;

            /// <summary>
            /// Crée l'intercepteur, actif dès son ajout.
            /// </summary>
            /// <param name="action">Action exécutée sur Retour.</param>
            public RetourPleinEcran(Action action) : base(true) => _action = action;

            /// <inheritdoc />
            public override void HandleOnBackPressed() => _action();
        }
#endif
    }
}
