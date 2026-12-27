using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace StlExplorerClient.WinUI
{
    /// <summary>
    /// Mémorise la place de la fenêtre (taille, position, écran, état agrandi) et la
    /// rétablit à l'ouverture suivante. Les valeurs sont en pixels physiques.
    /// </summary>
    internal static class GeometrieFenetre
    {
        private const string Cle = "geometrie_fenetre";
        private const int Debord = 16;

        private static AppWindow? _fenetre;
        private static RectInt32 _normale;
        private static PointInt32 _centre;
        private static bool _agrandie;

        /// <summary>Rétablit la géométrie mémorisée puis suit ses changements.</summary>
        /// <param name="fenetre">Fenêtre principale, pas encore activée.</param>
        public static void Suivre(Microsoft.UI.Xaml.Window fenetre)
        {
            _fenetre = fenetre.AppWindow;
            Restaurer(_fenetre);

            // Lecture différée : les états intermédiaires (sortie du plein écran) sont ignorés.
            var file = fenetre.DispatcherQueue;
            _fenetre.Changed += (_, _) => file.TryEnqueue(Relever);
            _fenetre.Closing += (_, _) =>
            {
                Relever();
                Enregistrer();
                _fenetre = null;
            };
            // Enregistre aussi à la perte du focus, au cas où Closing ne serait pas levé.
            fenetre.Activated += (_, e) =>
            {
                if (e.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated)
                    Enregistrer();
            };
        }

        /// <summary>Écrit la dernière géométrie relevée dans les préférences.</summary>
        public static void Enregistrer()
        {
            if (_normale.Width <= 0 || _normale.Height <= 0) return;
            Preferences.Default.Set(Cle, string.Join(';',
                _normale.X, _normale.Y, _normale.Width, _normale.Height,
                _centre.X, _centre.Y, _agrandie ? 1 : 0));
        }

        /// <summary>Relève la géométrie, hors plein écran et fenêtre réduite.</summary>
        private static void Relever()
        {
            if (_fenetre?.Presenter is not OverlappedPresenter presentateur) return;
            if (presentateur.State == OverlappedPresenterState.Minimized) return;

            var position = _fenetre.Position;
            var taille = _fenetre.Size;
            if (position.X <= -32000) return;

            _agrandie = presentateur.State == OverlappedPresenterState.Maximized;
            _centre = new PointInt32(position.X + taille.Width / 2, position.Y + taille.Height / 2);
            if (!_agrandie)
                _normale = new RectInt32(position.X, position.Y, taille.Width, taille.Height);
        }

        /// <summary>Place la fenêtre ; agrandie tant que rien n'est mémorisé.</summary>
        /// <param name="appWindow">Fenêtre à placer.</param>
        private static void Restaurer(AppWindow appWindow)
        {
            var memoire = Lire();
            var ecran = memoire is { } m
                ? DisplayArea.GetFromPoint(m.Centre, DisplayAreaFallback.Nearest)
                : DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest);
            if (ecran == null) return;

            var zone = ecran.WorkArea;
            _agrandie = memoire?.Agrandie ?? true;
            _normale = Ramener(memoire?.Normale ?? ParDefaut(zone), zone);
            _centre = new PointInt32(_normale.X + _normale.Width / 2, _normale.Y + _normale.Height / 2);

            // Deux fois : le premier déplacement peut changer de DPI et redimensionner la fenêtre.
            appWindow.MoveAndResize(_normale);
            appWindow.MoveAndResize(_normale);

            if (_agrandie && appWindow.Presenter is OverlappedPresenter presentateur)
                presentateur.Maximize();
        }

        /// <summary>Taille de la fenêtre non agrandie au premier lancement.</summary>
        /// <param name="zone">Zone utile de l'écran.</param>
        private static RectInt32 ParDefaut(RectInt32 zone)
        {
            var largeur = zone.Width * 4 / 5;
            var hauteur = zone.Height * 4 / 5;
            return new RectInt32(zone.X + (zone.Width - largeur) / 2,
                zone.Y + (zone.Height - hauteur) / 2, largeur, hauteur);
        }

        /// <summary>
        /// Ramène un rectangle dans la zone utile, en tolérant les bordures invisibles
        /// d'une fenêtre ancrée sur un bord.
        /// </summary>
        /// <param name="voulu">Rectangle souhaité.</param>
        /// <param name="zone">Zone utile de l'écran.</param>
        private static RectInt32 Ramener(RectInt32 voulu, RectInt32 zone)
        {
            var largeur = Math.Min(voulu.Width, zone.Width + 2 * Debord);
            var hauteur = Math.Min(voulu.Height, zone.Height + Debord);
            var x = Math.Clamp(voulu.X, zone.X - Debord, zone.X + zone.Width + Debord - largeur);
            var y = Math.Clamp(voulu.Y, zone.Y, zone.Y + zone.Height + Debord - hauteur);
            return new RectInt32(x, y, largeur, hauteur);
        }

        /// <summary>Lit la géométrie mémorisée, ou null si elle est absente ou illisible.</summary>
        private static (RectInt32 Normale, PointInt32 Centre, bool Agrandie)? Lire()
        {
            var champs = Preferences.Default.Get(Cle, "").Split(';');
            if (champs.Length != 7) return null;

            var v = new int[champs.Length];
            for (var i = 0; i < champs.Length; i++)
                if (!int.TryParse(champs[i], out v[i])) return null;
            if (v[2] <= 0 || v[3] <= 0) return null;

            return (new RectInt32(v[0], v[1], v[2], v[3]), new PointInt32(v[4], v[5]), v[6] == 1);
        }
    }
}
