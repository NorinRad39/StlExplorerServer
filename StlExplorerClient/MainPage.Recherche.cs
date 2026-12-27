namespace StlExplorerClient
{
    public partial class MainPage
    {
        /// <summary>
        /// Hauteur d'une liste de suggestions hors mode recherche.
        /// </summary>
        private const double HauteurListeNormale = 120;

        /// <summary>
        /// Vrai quand la page est réorganisée autour de la liste ouverte (Android).
        /// </summary>
        private bool _modeRecherche;

        /// <summary>
        /// Vrai pendant la fermeture du clavier par le code : aucune liste ne doit se rouvrir.
        /// </summary>
        private bool _fermetureRecherche;

        /// <summary>
        /// Vrai quand une actualisation du mode recherche est déjà en file d'attente.
        /// </summary>
        private bool _actualisationRecherchePrevue;

        /// <summary>
        /// Vrai pendant qu'un rechargement des modèles est demandé par l'ouverture d'une liste.
        /// </summary>
        private bool _rechargementEnCours;

        /// <summary>
        /// Dernière famille choisie, pour replacer la liste au même endroit.
        /// </summary>
        private string? _dernierChoixFamille;

        /// <summary>
        /// Dernier sujet choisi, pour replacer la liste au même endroit.
        /// </summary>
        private string? _dernierChoixSujet;

        /// <summary>
        /// Dernier modèle choisi, pour replacer la liste au même endroit.
        /// </summary>
        private string? _dernierChoixModele;

        /// <summary>
        /// Marges intérieures du contenu avant l'entrée en mode recherche.
        /// </summary>
        private Thickness _paddingContenuAvant;

        /// <summary>
        /// Les trois champs de recherche, dans l'ordre de saisie.
        /// </summary>
        private Entry[] ChampsRecherche => new[] { FamilleEntry, SujetEntry, ModeleEntry };

        /// <summary>
        /// Donne le conteneur de la liste de suggestions d'un champ.
        /// </summary>
        /// <param name="champ">Champ de recherche.</param>
        private Border ConteneurDe(Entry champ) =>
            champ == FamilleEntry ? FamilleListContainer
            : champ == SujetEntry ? SujetListContainer
            : ModeleListContainer;

        /// <summary>
        /// Donne la liste de suggestions d'un champ.
        /// </summary>
        /// <param name="champ">Champ de recherche.</param>
        private CollectionView VueDe(Entry champ) =>
            champ == FamilleEntry ? FamilleCollectionView
            : champ == SujetEntry ? SujetCollectionView
            : ModeleCollectionView;

        /// <summary>
        /// Donne le champ dont la liste est ouverte, ou null.
        /// </summary>
        private Entry? ChampListeOuverte() =>
            ChampsRecherche.FirstOrDefault(champ => ConteneurDe(champ).IsVisible);

        /// <summary>
        /// Recharge les suggestions d'un champ.
        /// </summary>
        /// <param name="champ">Champ de recherche.</param>
        /// <param name="filtre">Texte que les suggestions doivent contenir.</param>
        private void ActualiserSuggestions(Entry champ, string filtre = "")
        {
            if (champ == FamilleEntry) UpdateFamilles(filtre);
            else if (champ == SujetEntry) UpdateSujets(filtre);
            else UpdateModeles(filtre);
        }

        /// <summary>
        /// Branche la validation au clavier, le suivi des listes et, sur Android, le toucher des champs.
        /// </summary>
        private void InitialiserRecherche()
        {
            foreach (var champ in ChampsRecherche)
            {
                champ.Completed += OnRechercheValidee;
                ConteneurDe(champ).PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(VisualElement.IsVisible)) return;
                    ActualiserModeRecherche();
                    if (ConteneurDe(champ).IsVisible) _ = RechargerModelesSiAbsentsAsync();
                };
#if ANDROID
                champ.HandlerChanged += (_, _) =>
                {
                    if (champ.Handler?.PlatformView is not Android.Widget.EditText natif) return;

                    natif.ImeOptions |= (Android.Views.InputMethods.ImeAction)Android.Views.InputMethods.ImeFlags.NoExtractUi;

                    var departX = 0f;
                    var departY = 0f;
                    natif.Touch += (_, args) =>
                    {
                        args.Handled = false;
                        if (args.Event is not { } geste) return;
                        if (geste.Action == Android.Views.MotionEventActions.Down)
                        {
                            departX = geste.RawX;
                            departY = geste.RawY;
                        }

                        if (geste.Action != Android.Views.MotionEventActions.Up) return;
                        if (geste.EventTime - geste.DownTime >= Android.Views.ViewConfiguration.LongPressTimeout) return;

                        var tolerance = Android.Views.ViewConfiguration.Get(natif.Context!)?.ScaledTouchSlop ?? 0;
                        if (Math.Abs(geste.RawX - departX) > tolerance || Math.Abs(geste.RawY - departY) > tolerance) return;
                        if (_fermetureRecherche) return;

                        if (!ConteneurDe(champ).IsVisible) OuvrirListe(champ);
                        else if (_modeRecherche) PlacerChampEnHaut(champ);
                    };
                };
#endif
            }
        }

        /// <summary>
        /// Redemande les modèles au serveur quand une liste s'ouvre alors qu'aucun n'est chargé,
        /// par exemple après un démarrage hors du réseau de la maison.
        /// </summary>
        private async Task RechargerModelesSiAbsentsAsync()
        {
            if (_rechargementEnCours || _allModeles.Count > 0) return;

            _rechargementEnCours = true;
            try
            {
                await RafraichirModelesAsync();

                if (_allModeles.Count > 0 && ChampListeOuverte() is { } champ)
                    ActualiserSuggestions(champ, champ.Text ?? "");
            }
            finally
            {
                _rechargementEnCours = false;
            }
        }

        /// <summary>
        /// Ouvre la liste complète d'un champ, ferme les autres et se place sur la valeur courante.
        /// </summary>
        /// <param name="champ">Champ de recherche.</param>
        private void OuvrirListe(Entry champ)
        {
            FermerAutresListes(champ);
            ActualiserSuggestions(champ);
            ConteneurDe(champ).IsVisible = true;

            var dernier = champ == FamilleEntry ? _dernierChoixFamille
                : champ == SujetEntry ? _dernierChoixSujet
                : _dernierChoixModele;
            PositionnerListe(VueDe(champ), string.IsNullOrWhiteSpace(champ.Text) ? dernier : champ.Text);
        }

        /// <summary>
        /// Ouvre la liste d'un champ si elle est fermée, la ferme sinon.
        /// </summary>
        /// <param name="champ">Champ de recherche.</param>
        private void BasculerListe(Entry champ)
        {
            if (ConteneurDe(champ).IsVisible) ConteneurDe(champ).IsVisible = false;
            else OuvrirListe(champ);
        }

        /// <summary>
        /// Ferme les listes des deux autres champs.
        /// </summary>
        /// <param name="champ">Champ dont la liste est conservée.</param>
        private void FermerAutresListes(Entry champ)
        {
            foreach (var autre in ChampsRecherche)
                if (autre != champ) ConteneurDe(autre).IsVisible = false;
        }

        /// <summary>
        /// Ferme les trois listes de suggestions.
        /// </summary>
        private void FermerListes()
        {
            foreach (var champ in ChampsRecherche)
                ConteneurDe(champ).IsVisible = false;
        }

        /// <summary>
        /// Ouvre ou ferme la liste d'un champ à la suite d'un changement de son texte.
        /// </summary>
        /// <param name="champ">Champ modifié.</param>
        /// <param name="texte">Nouveau texte du champ.</param>
        private void ActualiserListeSaisie(Entry champ, string? texte)
        {
            var ouvrir = !_majProgrammatique && (champ.IsFocused || !string.IsNullOrWhiteSpace(texte));
            if (ouvrir && _fermetureRecherche) return;

            ConteneurDe(champ).IsVisible = ouvrir;
            if (ouvrir) FermerAutresListes(champ);
        }

        /// <summary>
        /// Sur Android, masque le clavier et retire le focus des champs de recherche.
        /// </summary>
        private void FermerClavier()
        {
            if (DeviceInfo.Platform != DevicePlatform.Android) return;

            foreach (var champ in ChampsRecherche)
            {
                if (!champ.IsFocused) continue;
                _fermetureRecherche = true;
                _ = champ.HideSoftInputAsync(CancellationToken.None);
                champ.Unfocus();
                Dispatcher.Dispatch(() => _fermetureRecherche = false);
            }
        }

        /// <summary>
        /// Valide la saisie au clavier : choisit la valeur exacte ou, sur Android, l'unique suggestion restante.
        /// </summary>
        private void OnRechercheValidee(object? sender, EventArgs e)
        {
            if (sender is not Entry champ) return;

            var texte = champ.Text?.Trim() ?? "";
            ActualiserSuggestions(champ, texte);
            if (VueDe(champ).ItemsSource is not List<string> valeurs) return;

            var choix = valeurs.FirstOrDefault(v => string.Equals(v, texte, StringComparison.OrdinalIgnoreCase))
                ?? (DeviceInfo.Platform == DevicePlatform.Android && texte.Length > 0 && valeurs.Count == 1
                    ? valeurs[0]
                    : null);

            if (choix == null) FermerClavier();
            else if (champ == FamilleEntry) ChoisirFamille(choix);
            else if (champ == SujetEntry) ChoisirSujet(choix);
            else ChoisirModele(choix);
        }

        /// <summary>
        /// Fait défiler une liste jusqu'à une valeur, une fois la liste mise en page.
        /// </summary>
        /// <param name="vue">Liste de suggestions.</param>
        /// <param name="valeur">Valeur à centrer.</param>
        private void PositionnerListe(CollectionView vue, string? valeur)
        {
            if (string.IsNullOrWhiteSpace(valeur)) return;

            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(80), () =>
            {
                if (vue.Parent is not VisualElement { IsVisible: true }) return;
                if (vue.ItemsSource is not List<string> valeurs) return;

                var index = valeurs.FindIndex(v => string.Equals(v, valeur, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) vue.ScrollTo(index, position: ScrollToPosition.Center, animate: false);
            });
        }

        /// <summary>
        /// Programme l'entrée ou la sortie du mode recherche, après les changements en cours.
        /// </summary>
        private void ActualiserModeRecherche()
        {
            if (_actualisationRecherchePrevue) return;
            _actualisationRecherchePrevue = true;

            Dispatcher.Dispatch(() =>
            {
                _actualisationRecherchePrevue = false;
                if (DeviceInfo.Platform == DevicePlatform.Android && !_pleinEcran && ChampListeOuverte() != null)
                    AppliquerModeRecherche();
                else
                    SortirModeRecherche();
            });
        }

        /// <summary>
        /// Masque l'aperçu, agrandit la liste ouverte et remonte son champ en haut de l'écran.
        /// </summary>
        private void AppliquerModeRecherche()
        {
            var actif = ChampListeOuverte();
            if (actif == null) return;

            if (!_modeRecherche)
            {
                _paddingContenuAvant = ContenuPrincipal.Padding;
                _modeRecherche = true;
            }

            var deuxColonnes = Corps.Width >= LargeurDeuxColonnes;
            SceneColonne.IsVisible = false;
            LigneA.Height = deuxColonnes ? GridLength.Star : new GridLength(0);
            Grid.SetColumnSpan(NavColonne, deuxColonnes ? 2 : 1);
            EnTetePanel.IsVisible = !deuxColonnes;

            var hauteur = Math.Clamp(RacinePage.Height * 0.35, HauteurListeNormale, 300);
            foreach (var champ in ChampsRecherche)
                ConteneurDe(champ).HeightRequest = champ == actif ? hauteur : HauteurListeNormale;

            PlacerChampEnHaut(actif);
        }

        /// <summary>
        /// Ajoute la place nécessaire sous le contenu puis fait défiler jusqu'au champ actif.
        /// </summary>
        /// <param name="champ">Champ dont la liste est ouverte.</param>
        private void PlacerChampEnHaut(Entry champ)
        {
            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(80), () =>
            {
                if (!_modeRecherche || !ConteneurDe(champ).IsVisible) return;
                if (champ.Parent?.Parent is not VisualElement cadre) return;

                var resteVisible = ScrollPrincipal.Height - cadre.Height - ConteneurDe(champ).HeightRequest;
                ContenuPrincipal.Padding = new Thickness(
                    _paddingContenuAvant.Left,
                    _paddingContenuAvant.Top,
                    _paddingContenuAvant.Right,
                    Math.Max(resteVisible, _paddingContenuAvant.Bottom));

                Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(80), async () =>
                {
                    if (!_modeRecherche || !ConteneurDe(champ).IsVisible) return;
                    await ScrollPrincipal.ScrollToAsync(cadre, ScrollToPosition.Start, false);
                });
            });
        }

        /// <summary>
        /// Restaure la disposition d'avant la recherche. Sans effet hors mode recherche.
        /// </summary>
        private void SortirModeRecherche()
        {
            if (!_modeRecherche) return;
            _modeRecherche = false;

            SceneColonne.IsVisible = true;
            ContenuPrincipal.Padding = _paddingContenuAvant;
            foreach (var champ in ChampsRecherche)
                ConteneurDe(champ).HeightRequest = HauteurListeNormale;
            LigneA.Height = GridLength.Star;
            Grid.SetColumnSpan(NavColonne, 1);
            EnTetePanel.IsVisible = true;
            AdapterDisposition();
            _ = ScrollPrincipal.ScrollToAsync(0, 0, false);
        }

        /// <summary>
        /// Le bouton Retour ferme d'abord la liste ouverte.
        /// </summary>
        /// <returns>Vrai si le retour a été consommé.</returns>
        protected override bool OnBackButtonPressed()
        {
            if (ChampListeOuverte() == null) return base.OnBackButtonPressed();

            FermerClavier();
            FermerListes();
            return true;
        }
    }
}
