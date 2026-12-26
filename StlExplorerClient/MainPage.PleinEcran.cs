using StlExplorerClient.Services;

namespace StlExplorerClient
{
    public partial class MainPage
    {
        private bool _pleinEcran;
        private Thickness _margeSceneAvant;
        private double _espacementSceneAvant;
        private bool _paysage;
        private bool _reprendrePleinEcran;

        /// <summary>
        /// Vrai sur un téléphone Android tenu à l'horizontale.
        /// </summary>
        private static bool EstPaysageTelephone =>
            DeviceInfo.Platform == DevicePlatform.Android
            && DeviceInfo.Idiom == DeviceIdiom.Phone
            && DeviceDisplay.Current.MainDisplayInfo.Orientation == DisplayOrientation.Landscape;

        /// <summary>
        /// Entre en plein écran au passage à l'horizontale et en sort au retour à la verticale.
        /// </summary>
        /// <param name="width">Largeur allouée à la page.</param>
        /// <param name="height">Hauteur allouée à la page.</param>
        protected override void OnSizeAllocated(double width, double height)
        {
            base.OnSizeAllocated(width, height);
            if (width <= 0 || height <= 0) return;

            var paysage = EstPaysageTelephone;
            if (paysage == _paysage) return;
            _paysage = paysage;

            Dispatcher.Dispatch(() =>
            {
                if (paysage) EntrerPleinEcran();
                else QuitterPleinEcran();
                ActualiserBoutonsViewer();
#if ANDROID
                PleinEcranService.Reappliquer();
#endif
            });
        }

        /// <summary>
        /// Affiche les boutons posés sur le modèle, sauf en plein écran à l'horizontale sur téléphone.
        /// </summary>
        private void ActualiserBoutonsViewer()
        {
            AppliquerBordABord(_pleinEcran && EstPaysageTelephone);
            var visibles = Viewer3DWebView.IsVisible && !(_pleinEcran && EstPaysageTelephone);
            BtnRetourImages.IsVisible = visibles && !_pleinEcran;
            BtnPleinEcran.IsVisible = visibles
                && (DeviceInfo.Platform == DevicePlatform.WinUI || DeviceInfo.Platform == DevicePlatform.Android);
        }

        /// <summary>
        /// Sur Android, retire ou rétablit le retrait de zone sûre autour du viewer.
        /// </summary>
        /// <param name="actif">Vrai pour occuper tout l'écran, encoche comprise.</param>
        private void AppliquerBordABord(bool actif)
        {
#if ANDROID
            foreach (var zone in new Layout[] { RacinePage, Corps, SceneColonne, PlateauGrille })
            {
                if (actif) zone.SafeAreaEdges = SafeAreaEdges.None;
                else zone.ClearValue(Microsoft.Maui.Controls.Layout.SafeAreaEdgesProperty);
            }
#endif
        }

        /// <summary>
        /// Entre en plein écran ou en sort.
        /// </summary>
        private void OnPleinEcranClicked(object? sender, EventArgs e)
        {
            if (_pleinEcran) QuitterPleinEcran();
            else EntrerPleinEcran();
        }

        /// <summary>
        /// Étend le viewer 3D à tout l'écran sans déplacer ni recharger la WebView.
        /// </summary>
        private void EntrerPleinEcran()
        {
            if (_pleinEcran || !Viewer3DWebView.IsVisible) return;
            FermerClavier();
            FermerListes();
            SortirModeRecherche();
            _pleinEcran = true;

            _margeSceneAvant = SceneColonne.Padding;
            _espacementSceneAvant = SceneColonne.RowSpacing;

            AfficherHabillage(false);
            SceneColonne.Padding = new Thickness(0);
            SceneColonne.RowSpacing = 0;
            ApercuBorder.StrokeThickness = 0;
            ApercuBorder.StrokeShape = new Microsoft.Maui.Controls.Shapes.Rectangle();
            EtendreScene();
            DecrireBoutonPleinEcran("reduire_ecran.png", "Quitter le plein écran (Échap)");

#if WINDOWS
            BrancherEchapViewer3D();
#endif
            PleinEcranService.Activer(QuitterPleinEcran);
            ActualiserBoutonsViewer();
        }

        /// <summary>
        /// Restaure la disposition d'avant le plein écran. Sans effet hors plein écran.
        /// </summary>
        private void QuitterPleinEcran()
        {
            if (!_pleinEcran) return;
            _pleinEcran = false;

            PleinEcranService.Desactiver();
            ApercuBorder.ClearValue(Border.StrokeThicknessProperty);
            ApercuBorder.ClearValue(Border.StrokeShapeProperty);
            SceneColonne.Padding = _margeSceneAvant;
            SceneColonne.RowSpacing = _espacementSceneAvant;
            Grid.SetRowSpan(SceneColonne, 1);
            Grid.SetColumnSpan(SceneColonne, 1);
            AfficherHabillage(true);
            AdapterDisposition();
            DecrireBoutonPleinEcran("plein_ecran.png", "Plein écran");
            ActualiserBoutonsViewer();
        }

        /// <summary>
        /// Change l'icône et le libellé d'accessibilité du bouton de plein écran.
        /// </summary>
        /// <param name="icone">Nom de l'image à afficher.</param>
        /// <param name="libelle">Texte d'info-bulle et de lecteur d'écran.</param>
        private void DecrireBoutonPleinEcran(string icone, string libelle)
        {
            BtnPleinEcran.ImageSource = icone;
            ToolTipProperties.SetText(BtnPleinEcran, libelle);
            SemanticProperties.SetDescription(BtnPleinEcran, libelle);
        }

        /// <summary>
        /// Fait occuper à la scène les deux colonnes et les deux lignes du corps.
        /// </summary>
        private void EtendreScene()
        {
            Grid.SetRow(SceneColonne, 0);
            Grid.SetColumn(SceneColonne, 0);
            Grid.SetRowSpan(SceneColonne, 2);
            Grid.SetColumnSpan(SceneColonne, 2);
        }

        /// <summary>
        /// Affiche ou masque tout ce qui entoure le viewer.
        /// </summary>
        /// <param name="visible">Vrai pour afficher.</param>
        private void AfficherHabillage(bool visible)
        {
            EnTetePanel.IsVisible = visible;
            BandeauxPanel.IsVisible = visible;
            NavColonne.IsVisible = visible;
            BandeauUpload.IsVisible = visible;
            DebugLogPanel.IsVisible = visible;
        }

#if WINDOWS
        private bool _echapViewer3DBranche;

        /// <summary>
        /// Quand le focus est dans la WebView, les touches n'atteignent pas la page MAUI :
        /// viewer3d.html signale Échap par un message WebView2.
        /// </summary>
        private void BrancherEchapViewer3D()
        {
            if (_echapViewer3DBranche) return;
            if (Viewer3DWebView.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.WebView2 natif) return;

            natif.WebMessageReceived += (_, args) =>
            {
                if (args.TryGetWebMessageAsString() == "echap") QuitterPleinEcran();
            };
            _echapViewer3DBranche = true;
        }
#endif
    }
}
