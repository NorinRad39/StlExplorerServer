using System.Net.Http.Json;
using System.Net.Http.Headers;
using ClassLibStlExploServ;
using StlExplorerClient.Services;

namespace StlExplorerClient
{
    // DTOs pour le statut et la progression du scan
    file record ScanStatusDto(bool ScanEnCours);
    file record ScanProgressDto(int Progression, string Phase, int ElapsedSeconds);
   file record ScanLogDto(List<string> Entries, int TotalCount);

    public partial class MainPage : ContentPage
    {
        private List<ModeleResume> _allModeles = new();
        private List<string> _currentImages = new();
        private int _currentImageIndex = -1;
        private HttpClient? _httpClient;
        private ModeleResume? _modeleCourant;

        // Vrai pendant qu'un champ est rempli par le code (et non par l'utilisateur) :
        // évite à la fois le vidage en cascade des champs enfants et l'ouverture des listes déroulantes.
        private bool _majProgrammatique;
        private List<Fichier3D> _currentFichiers3D = new();
        private bool _viewer3DVisible;

        private bool _dataLoaded;
        private CancellationTokenSource? _scanPollCts;
       private int _lastScanLogIndex;
       private readonly List<string> _debugLogs = new();
       private const int MaxDebugLogEntries = 200;

        // Défilement rapide entre les modèles du sujet courant
        private List<ModeleResume> _modelesNavigation = new();
        private int _navIndex = -1;
        private bool _pageActive;
        private bool _paysageAuDepart;

        // Client HTTP dédié aux téléversements (timeout long, contrairement au client principal)
        private HttpClient? _uploadHttpClient;

        // Incrémenté à chaque changement de modèle : sert à ignorer les aperçus obsolètes
        private int _apercuJeton;

        // Le viewer 3D affiche une seule alerte fatale par session (WebGL absent, module JS en échec...)
        // pour ne pas spammer l'utilisateur si l'erreur se reproduit à chaque fichier 3D ouvert.
        private bool _erreurViewer3DAffichee;

        // Nombre de lignes du journal du viewer 3D déjà recopiées dans le journal de debug.
        private int _viewer3DLignesLues;

        // Suffixe anti-cache pour la page du viewer : change à chaque lancement de l'app,
        // pour qu'une mise à jour du serveur soit prise en compte sans vider le cache.
        private readonly long _sessionCacheBuster = DateTime.UtcNow.Ticks;

        public MainPage()
        {
            InitializeComponent();

            // Le panel d'actions (création de dossier, ajout de fichiers) n'est visible que sur Windows
            if (DeviceInfo.Platform == DevicePlatform.WinUI)
            {
                WindowsActionsPanel.IsVisible = true;
                BtnMenuActions.IsVisible = true;
            }

            // Le viewer 3D (Three.js) signale ses erreurs via une fausse navigation
            // stlviewerlog://... interceptée ici, plutôt qu'un écran vide sans indice.
            Viewer3DWebView.Navigating += OnViewer3DNavigating;

            Corps.SizeChanged += (_, _) => AdapterDisposition();
            FamilleEntry.TextChanged += (_, _) => MettreAJourFilAriane();
            SujetEntry.TextChanged += (_, _) => MettreAJourFilAriane();
            ModeleEntry.TextChanged += (_, _) => MettreAJourFilAriane();
            InitialiserRecherche();

            Loaded += OnPageLoaded;
        }

        // Largeur à partir de laquelle la navigation et le plateau se placent côte à côte.
        private const double LargeurDeuxColonnes = 760;
        private const double LargeurColonneNav = 340;

        /// <summary>
        /// Deux colonnes (navigation | plateau) quand la fenêtre est assez large ; sinon une
        /// seule colonne, le plateau au-dessus de la navigation.
        /// </summary>
        private void AdapterDisposition()
        {
            if (Corps.Width <= 0 || Corps.Height <= 0) return;

            if (Corps.Width >= LargeurDeuxColonnes)
            {
                ColonneA.Width = new GridLength(LargeurColonneNav);
                ColonneB.Width = GridLength.Star;
                LigneA.Height = GridLength.Star;
                LigneB.Height = new GridLength(0);
                Grid.SetRow(NavColonne, 0); Grid.SetColumn(NavColonne, 0);
                Grid.SetRow(SceneColonne, 0); Grid.SetColumn(SceneColonne, 1);
            }
            else
            {
                // Le plateau prend environ 45 % de la hauteur, la navigation défile dessous.
                ColonneA.Width = GridLength.Star;
                ColonneB.Width = new GridLength(0);
                LigneA.Height = new GridLength(Math.Clamp(Corps.Height * 0.45, 240, 420));
                LigneB.Height = GridLength.Star;
                Grid.SetRow(SceneColonne, 0); Grid.SetColumn(SceneColonne, 0);
                Grid.SetRow(NavColonne, 1); Grid.SetColumn(NavColonne, 0);
            }

            if (_pleinEcran) EtendreScene();
            if (_modeRecherche) AppliquerModeRecherche();
        }

        /// <summary>
        /// Affiche « Famille / Sujet / Modèle » dans l'en-tête, selon ce qui est renseigné.
        /// </summary>
        private void MettreAJourFilAriane()
        {
            var parties = new[] { FamilleEntry.Text, SujetEntry.Text, ModeleEntry.Text }
                .Select(t => t?.Trim())
                .Where(t => !string.IsNullOrEmpty(t));
            var fil = string.Join("  /  ", parties);
            FilArianeLabel.Text = fil.Length > 0 ? fil : "Catalogue";
        }

        private void OnMenuActionsClicked(object? sender, EventArgs e)
            => ActionsMenuPanel.IsVisible = !ActionsMenuPanel.IsVisible;

        /// <summary>
        /// Intercepte les messages de diagnostic envoyés par viewer3d.html (voir reportLog() côté JS)
        /// sous forme de fausse navigation vers le pseudo-schéma stlviewerlog://, et les redirige
        /// vers le journal de debug de l'application (utile notamment sur Android, où un échec du
        /// viewer 3D — WebGL absent, module Three.js pas encore chargé, CDN injoignable — se traduisait
        /// jusqu'ici par un écran vide sans aucun message).
        /// </summary>
        private void OnViewer3DNavigating(object? sender, WebNavigatingEventArgs e)
        {
            const string prefixe = "stlviewerlog://";
            if (string.IsNullOrEmpty(e.Url) || !e.Url.StartsWith(prefixe, StringComparison.OrdinalIgnoreCase))
                return;

            e.Cancel = true;

            string message;
            try { message = Uri.UnescapeDataString(e.Url.Substring(prefixe.Length)); }
            catch { message = e.Url.Substring(prefixe.Length); }

            const string marqueurFatal = "FATAL:";
            bool fatal = message.StartsWith(marqueurFatal, StringComparison.OrdinalIgnoreCase);
            if (fatal) message = message.Substring(marqueurFatal.Length).Trim();

            LogDebug($"🧊 [Viewer3D] {message}");

            if (fatal && !_erreurViewer3DAffichee)
            {
                _erreurViewer3DAffichee = true;
                _ = DisplayAlert("Aperçu 3D indisponible", message, "OK");
            }
        }

       /// <summary>
       /// Ajoute une entrée horodatée dans le journal de debug visible par l'utilisateur.
       /// </summary>
       private void LogDebug(string message)
       {
           var entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
           _debugLogs.Add(entry);
           if (_debugLogs.Count > MaxDebugLogEntries)
               _debugLogs.RemoveAt(0);
           MainThread.BeginInvokeOnMainThread(() =>
           {
               DebugLogLabel.Text = string.Join("\n", _debugLogs);
               _ = DebugLogScrollView.ScrollToAsync(0, double.MaxValue, false);
           });
       }

       private void OnToggleDebugLogClicked(object? sender, EventArgs e)
       {
           DebugLogScrollView.IsVisible = !DebugLogScrollView.IsVisible;
           BtnToggleDebugLog.Text = DebugLogScrollView.IsVisible ? "▲" : "▼";
       }

       private void OnClearDebugLogClicked(object sender, EventArgs e)
       {
           _debugLogs.Clear();
           DebugLogLabel.Text = "";
       }

       /// <summary>
       /// Calcule le temps restant estimé du scan à partir du pourcentage et du temps écoulé.
       /// </summary>
       private static string CalculerEta(int pourcentage, int elapsedSeconds)
       {
           if (pourcentage <= 0 || elapsedSeconds <= 3)
               return "estimation...";

           double totalEstime = elapsedSeconds / (pourcentage / 100.0);
           double restant = totalEstime - elapsedSeconds;

           if (restant < 5) return "< 5s";
           if (restant < 60) return $"~{(int)restant}s restant";
           int minutes = (int)(restant / 60);
           int secondes = (int)(restant % 60);
           return $"~{minutes}m {secondes:D2}s restant";
       }

        private async void OnPageLoaded(object? sender, EventArgs e)
        {
#if WINDOWS
            BrancherClavierWindows();
#endif
#if ANDROID
            BrancherTactileViewer3D();
#endif
            if (!_dataLoaded)
            {
                _dataLoaded = true;
                await LoadDataAsync();
            }
        }

        private async Task LoadDataAsync()
        {
            try 
            {
                var handler = new HttpClientHandler
                {
                    // Désactiver le proxy système pour éviter les timeouts sur le réseau local/NAS
                    UseProxy = false
                };

                // Lire l'URL du serveur depuis les préférences (configurable dans la page Config).
                // Par défaut : le nom de domaine du reverse proxy, valable depuis n'importe
                // quel réseau — les anciennes valeurs (10.0.2.2 pour l'émulateur, localhost)
                // ne fonctionnaient ni sur un vrai téléphone ni hors du PC serveur.
                var serverUrl = Preferences.Get(ConfigPage.ServerUrlKey, ConfigPage.DefaultServerUrl)
                                           .TrimEnd('/');

                // Aucune dérogation sur la validation du certificat : le serveur est joint
                // par son nom de domaine, dont le certificat est valide. Accepter n'importe
                // quel certificat (ce que faisait l'ancienne version sur Android) exposait
                // la session à une interception, y compris sur le réseau local.
                _httpClient = new HttpClient(handler)
                {
                    BaseAddress = new Uri(serverUrl + "/"),
                    Timeout = TimeSpan.FromSeconds(30) // Timeout global raisonnable
                };
                LogDebug($"Connexion au serveur : {serverUrl}");

                // Démarrer le polling immédiatement (avant le chargement des données)
                // pour que la barre de progression s'affiche dès que possible.
                if (_scanPollCts == null)
                    DemarrerPollingStatutScan();

                // Vérifier en arrière-plan si une nouvelle version de l'app est publiée sur le NAS
                _ = VerifierMisesAJourAsync(silencieux: true);

                // Charger les modèles avec retry si le serveur est occupé (scan en cours au démarrage)
                await ChargerModelesAvecRetryAsync();
            }
            catch (Exception ex)
            {
                // Un échec de validation du certificat remonte sous forme d'exception
                // imbriquée peu parlante : on le nomme explicitement pour éviter une
                // longue enquête si le certificat expire ou si l'URL ne correspond pas.
                var message = EstErreurCertificat(ex)
                    ? "Certificat HTTPS refusé par le système.\n\n"
                      + "Vérifie que l'adresse du serveur correspond bien au nom du certificat "
                      + "et que celui-ci n'a pas expiré.\n\nDétail : " + ex.Message
                    : "Impossible de contacter le serveur : " + ex.Message;

                LogDebug($"❌ Erreur connexion serveur : {ex.Message}");
                try
                {
                    await DisplayAlert("Erreur", message, "OK");
                }
                catch
                {
                    System.Diagnostics.Debug.WriteLine($"Erreur serveur : {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Indique si l'exception (ou l'une de ses causes) vient d'un refus de certificat TLS.
        /// </summary>
        private static bool EstErreurCertificat(Exception? ex)
        {
            for (; ex != null; ex = ex.InnerException)
            {
                if (ex is System.Security.Authentication.AuthenticationException)
                    return true;

                if (ex.Message.Contains("certificat", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Charge la liste des modèles avec un mécanisme de retry automatique.
        /// Si le serveur est occupé par un scan, arrête les tentatives et laisse
        /// le polling recharger les modèles automatiquement à la fin du scan.
        /// </summary>
        private async Task ChargerModelesAvecRetryAsync()
        {
            if (_httpClient == null) return;

            const int maxRetries = 6;  // 6 × 5s = 30s max d'attente
            for (int tentative = 1; tentative <= maxRetries; tentative++)
            {
                // Vérifier d'abord si un scan est en cours (endpoint léger, pas de DB)
                try
                {
                    using var statusCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    var status = await _httpClient.GetFromJsonAsync<ScanStatusDto>(
                        "/api/Metadata/scan-status", statusCts.Token);

                    if (status?.ScanEnCours == true)
                    {
                        LogDebug("⏳ Scan en cours — chargement des modèles reporté (automatique à la fin du scan).");
                        return; // Le polling appellera RafraichirModelesAsync() quand le scan se termine
                    }
                }
                catch { /* scan-status indisponible, on tente le chargement quand même */ }

                // Pas de scan en cours → tenter de charger les modèles
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var response = await _httpClient.GetFromJsonAsync<List<ModeleResume>>(
                        "/api/Metadata/modelesResume", cts.Token);

                    if (response != null)
                    {
                        _allModeles = response;
                        LogDebug($"✅ {response.Count} modèle(s) chargé(s)");
                        await MainThread.InvokeOnMainThreadAsync(() =>
                        {
                            UpdateFamilles();
                            UpdateSujets();
                            UpdateModeles();
                            RafraichirEtatInterface();
                        });
                        return; // Succès → on sort
                    }
                    else
                    {
                        LogDebug("⚠ Réponse vide du serveur (aucun modèle).");
                        return;
                    }
                }
                catch (Exception ex) when (tentative < maxRetries)
                {
                    LogDebug($"⏳ Tentative {tentative}/{maxRetries} — serveur pas prêt : {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5));
                }
            }

            LogDebug("❌ Impossible de charger les modèles après plusieurs tentatives.");
        }

        /// <summary>
        /// Recharge uniquement la liste des modèles sans réinitialiser le client HTTP.
        /// Utilisé après la fin d'un scan pour mettre à jour l'interface.
        /// </summary>
        private async Task RafraichirModelesAsync()
        {
            if (_httpClient == null) return;
            try
            {
                var response = await _httpClient.GetFromJsonAsync<List<ModeleResume>>("/api/Metadata/modelesResume");
                if (response != null)
                {
                    _allModeles = response;
                   LogDebug($"🔄 Modèles rafraîchis : {response.Count} modèle(s)");
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        UpdateFamilles();
                        UpdateSujets();
                        UpdateModeles();
                        RafraichirEtatInterface();
                    });
                }
            }
           catch (Exception ex)
           {
               LogDebug($"❌ Erreur rafraîchissement modèles : {ex.Message}");
           }
        }

        /// <summary>
        /// Démarre le polling toutes les 2 secondes pour surveiller l'état du scan.
        /// </summary>
        private void DemarrerPollingStatutScan()
        {
            _scanPollCts = new CancellationTokenSource();
            _ = PollScanStatutAsync(_scanPollCts.Token);
        }

        private async Task PollScanStatutAsync(CancellationToken token)
        {
            bool dernierEtatScanEnCours = false;
           LogDebug("📡 Polling du statut de scan démarré (toutes les 2s)");
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await timer.WaitForNextTickAsync(token);
                    if (_httpClient == null) continue;

                    var status = await _httpClient.GetFromJsonAsync<ScanStatusDto>(
                        "/api/Metadata/scan-status", token);
                    bool scanEnCours = status?.ScanEnCours ?? false;

                    if (scanEnCours)
                    {
                        var progress = await _httpClient.GetFromJsonAsync<ScanProgressDto>(
                            "/api/Metadata/scan-progress", token);
                        int pct = progress?.Progression ?? 0;
                        int elapsed = progress?.ElapsedSeconds ?? 0;
                        string phase = string.IsNullOrWhiteSpace(progress?.Phase)
                            ? "Scan en cours..."
                            : progress.Phase;
                        string eta = CalculerEta(pct, elapsed);

                       if (!dernierEtatScanEnCours)
                       {
                           LogDebug($"🔍 Scan détecté : {phase}");
                           _lastScanLogIndex = 0; // Réinitialiser pour récupérer tout le log du nouveau scan
                       }

                        // Récupérer les nouvelles entrées du journal de scan serveur
                        try
                        {
                            var scanLog = await _httpClient.GetFromJsonAsync<ScanLogDto>(
                                $"/api/Metadata/scan-log?fromIndex={_lastScanLogIndex}", token);
                            if (scanLog?.Entries != null)
                            {
                                foreach (var entry in scanLog.Entries)
                                    LogDebug($"📋 {entry}");
                                _lastScanLogIndex = scanLog.TotalCount;
                            }
                        }
                        catch { /* Le scan-log est optionnel, on continue si ça échoue */ }

                        await MainThread.InvokeOnMainThreadAsync(() =>
                        {
                            ScanProgressPanel.IsVisible = true;
                            ScanProgressBar.Progress = pct / 100.0;
                            ScanPercentLabel.Text = $"{pct}%";
                            ScanPhaseLabel.Text = phase;
                            ScanEtaLabel.Text = eta;
                        });
                    }
                    else
                    {
                        await MainThread.InvokeOnMainThreadAsync(() =>
                            ScanProgressPanel.IsVisible = false);

                        // Le scan vient de se terminer → récupérer les dernières entrées du log
                        if (dernierEtatScanEnCours)
                       {
                            try
                            {
                                var scanLog = await _httpClient.GetFromJsonAsync<ScanLogDto>(
                                    $"/api/Metadata/scan-log?fromIndex={_lastScanLogIndex}", token);
                                if (scanLog?.Entries != null)
                                {
                                    foreach (var entry in scanLog.Entries)
                                        LogDebug($"📋 {entry}");
                                    _lastScanLogIndex = scanLog.TotalCount;
                                }
                            }
                            catch { /* optionnel */ }

                           LogDebug("✅ Scan terminé — rechargement des modèles...");
                            await RafraichirModelesAsync();
                       }
                    }

                    dernierEtatScanEnCours = scanEnCours;
                }
                catch (OperationCanceledException) { break; }
               catch (Exception ex)
               {
                   LogDebug($"⚠ Erreur polling : {ex.Message}");
               }
            }
        }



        private void ClearChildEntries(params Entry[] entries)
        {
            if (_majProgrammatique) return;
            foreach (var entry in entries)
                entry.Text = "";
        }

        // ============================================
        // Mises à jour des CollectionViews (Suggestions)
        // ============================================
        private void UpdateFamilles(string filter = "")
        {
            var familles = _allModeles
                .Where(m => !string.IsNullOrEmpty(m.NomFamille))
                .Select(m => m.NomFamille!)
                .Distinct();

            if (!string.IsNullOrWhiteSpace(filter))
                familles = familles.Where(f => f.Contains(filter, StringComparison.OrdinalIgnoreCase));

            FamilleCollectionView.ItemsSource = familles.OrderBy(f => f).ToList();
        }

        private void UpdateSujets(string filter = "")
        {
            var familleFiltre = FamilleEntry.Text;
            var query = _allModeles.AsEnumerable();

            if (!string.IsNullOrWhiteSpace(familleFiltre))
                query = query.Where(m => m.NomFamille == familleFiltre);

            var sujets = query
                .Where(m => !string.IsNullOrEmpty(m.NomSujet))
                .Select(m => m.NomSujet!)
                .Distinct();

            if (!string.IsNullOrWhiteSpace(filter))
                sujets = sujets.Where(s => s.Contains(filter, StringComparison.OrdinalIgnoreCase));

            SujetCollectionView.ItemsSource = sujets.OrderBy(s => s).ToList();
        }

        private void UpdateModeles(string filter = "")
        {
            var familleFiltre = FamilleEntry.Text;
            var sujetFiltre = SujetEntry.Text;
            var query = _allModeles.AsEnumerable();

            if (!string.IsNullOrWhiteSpace(familleFiltre))
                query = query.Where(m => m.NomFamille == familleFiltre);
            if (!string.IsNullOrWhiteSpace(sujetFiltre))
                query = query.Where(m => m.NomSujet == sujetFiltre);

            var modeles = query
                .Where(m => !string.IsNullOrEmpty(m.Description))
                .Select(m => m.Description!)
                .Distinct();

            if (!string.IsNullOrWhiteSpace(filter))
                modeles = modeles.Where(m => m.Contains(filter, StringComparison.OrdinalIgnoreCase));

            ModeleCollectionView.ItemsSource = modeles.OrderBy(m => m).ToList();
        }

        // ============================================
        // Logique pour le champ "Famille"
        // ============================================
        private void OnFamilleTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateFamilles(e.NewTextValue);
            ActualiserListeSaisie(FamilleEntry, e.NewTextValue);
            ClearChildEntries(SujetEntry, ModeleEntry);
            UpdateSujets();
            UpdateModeles();
            RafraichirEtatInterface();
        }

        private void OnFamilleDropdownClicked(object sender, EventArgs e)
        {
            FermerClavier();
            BasculerListe(FamilleEntry);
        }

        private void OnFamilleSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.CurrentSelection.FirstOrDefault() is string selection)
            {
                FamilleCollectionView.SelectedItem = null;
                ChoisirFamille(selection);
            }
        }

        /// <summary>
        /// Retient la famille choisie puis ouvre la liste des sujets.
        /// </summary>
        /// <param name="famille">Valeur exacte de la liste.</param>
        private void ChoisirFamille(string famille)
        {
            _dernierChoixFamille = famille;
            FamilleEntry.Text = famille;
            FermerClavier();
            OuvrirListe(SujetEntry);
            RafraichirEtatInterface();
        }

        // ============================================
        // Logique pour le champ "Sujet"
        // ============================================
        private void OnSujetTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateSujets(e.NewTextValue);
            ActualiserListeSaisie(SujetEntry, e.NewTextValue);
            ClearChildEntries(ModeleEntry);
            UpdateModeles();
            RafraichirEtatInterface();
        }

        private void OnSujetDropdownClicked(object sender, EventArgs e)
        {
            FermerClavier();
            BasculerListe(SujetEntry);
        }

        private void OnSujetSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.CurrentSelection.FirstOrDefault() is string selection)
            {
                SujetCollectionView.SelectedItem = null;
                ChoisirSujet(selection);
            }
        }

        /// <summary>
        /// Retient le sujet choisi puis ouvre la liste des modèles de ce sujet.
        /// </summary>
        /// <param name="sujet">Valeur exacte de la liste.</param>
        private void ChoisirSujet(string sujet)
        {
            _dernierChoixSujet = sujet;
            _majProgrammatique = true;
            SujetEntry.Text = sujet;
            _majProgrammatique = false;

            // Déduire la famille si elle est vide et que le sujet n'existe que dans une seule famille
            // (sans vider les champs ni rouvrir les listes)
            _majProgrammatique = true;
            if (string.IsNullOrEmpty(FamilleEntry.Text))
            {
                var famillesDuSujet = _allModeles.Where(m => m.NomSujet == sujet)
                    .Select(m => m.NomFamille).Distinct().ToList();
                if (famillesDuSujet.Count == 1) FamilleEntry.Text = famillesDuSujet[0];
            }

            var famille = FamilleEntry.Text;
            var modele = ModeleEntry.Text;
            var homonymes = _allModeles.Where(m => m.Description == modele).ToList();
            if (homonymes.Count > 0 && !homonymes.Any(m => m.NomSujet == sujet
                    && (string.IsNullOrWhiteSpace(famille) || m.NomFamille == famille)))
            {
                ModeleEntry.Text = "";
            }
            _majProgrammatique = false;

            FermerClavier();
            OuvrirListe(ModeleEntry);
            RafraichirEtatInterface();
        }

        // ============================================
        // Logique pour le champ "Modèle"
        // ============================================
        private void OnModeleTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateModeles(e.NewTextValue);
            ActualiserListeSaisie(ModeleEntry, e.NewTextValue);
            LoadGalleryForModele(e.NewTextValue);
            RafraichirEtatInterface();
        }

        private void OnModeleDropdownClicked(object sender, EventArgs e)
        {
            FermerClavier();
            BasculerListe(ModeleEntry);
        }

        private void OnModeleSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.CurrentSelection.FirstOrDefault() is string selection)
            {
                ModeleCollectionView.SelectedItem = null;
                ChoisirModele(selection);
            }
        }

        /// <summary>
        /// Retient le modèle choisi, ferme les listes et charge son aperçu.
        /// </summary>
        /// <param name="nomModele">Valeur exacte de la liste.</param>
        private void ChoisirModele(string nomModele)
        {
            _dernierChoixModele = nomModele;
            _majProgrammatique = true;
            ModeleEntry.Text = nomModele;
            _majProgrammatique = false;

            // Déduire Famille et Sujet si vides, seulement quand les homonymes compatibles avec les
            // champs remplis n'en désignent qu'un (sans vider les champs ni rouvrir les listes)
            _majProgrammatique = true;
            var candidats = _allModeles.Where(m => m.Description == nomModele
                    && (string.IsNullOrEmpty(SujetEntry.Text) || m.NomSujet == SujetEntry.Text)
                    && (string.IsNullOrEmpty(FamilleEntry.Text) || m.NomFamille == FamilleEntry.Text))
                .ToList();
            var sujetsCandidats = candidats.Select(m => m.NomSujet).Distinct().ToList();
            var famillesCandidates = candidats.Select(m => m.NomFamille).Distinct().ToList();
            if (string.IsNullOrEmpty(SujetEntry.Text) && sujetsCandidats.Count == 1) SujetEntry.Text = sujetsCandidats[0];
            if (string.IsNullOrEmpty(FamilleEntry.Text) && famillesCandidates.Count == 1) FamilleEntry.Text = famillesCandidates[0];
            _majProgrammatique = false;

            FermerClavier();
            FermerListes();
            LoadGalleryForModele(nomModele);
            RafraichirEtatInterface();
        }

        // ============================================
        // Galerie d'images et contenu du modèle
        // ============================================
        private async void LoadGalleryForModele(string nomModele)
        {
            RetourAuxImages();

            // Jeton d'aperçu : si l'utilisateur change de modèle pendant le chargement,
            // la réponse tardive du serveur ne doit pas écraser le nouvel aperçu.
            var jeton = ++_apercuJeton;

            var modele = _allModeles.FirstOrDefault(m => m.Description == nomModele);

            // Modèle courant retenu ici, donc sur toutes les plateformes. Il n'était
            // affecté que dans UpdateWindowsActions(), qui sort immédiatement hors de
            // Windows : sur Android il restait nul, et l'aperçu 3D était bloqué par sa
            // propre garde « _modeleCourant == null » — le clic ne faisait rien.
            _modeleCourant = modele;

            if (modele != null && _httpClient != null)
            {
                try
                {
                    var images = await _httpClient.GetFromJsonAsync<List<string>>(
                        $"/api/Metadata/modele/{modele.ModeleID}/images");
                    if (jeton != _apercuJeton) return;

                    if (images != null && images.Count > 0)
                    {
                        _currentImages = images;
                        _currentImageIndex = 0;
                        await DisplayCurrentImageAsync();
                    }
                    else
                    {
                        ClearGallery();
                    }
                }
                catch
                {
                    if (jeton != _apercuJeton) return;
                    ClearGallery();
                }

                LoadContenuForModele(modele.ModeleID, jeton);
                return;
            }

            ClearGallery();
            ClearContenuPanels();
        }

        private void ClearGallery()
        {
            _currentImages.Clear();
            _currentImageIndex = -1;
            ModeleImage.Source = null;
            ImageCounterLabel.Text = "";
        }

        private async void LoadContenuForModele(int modeleId, int jeton)
        {
            if (_httpClient == null) { ClearContenuPanels(); return; }

            try
            {
                var contenu = await _httpClient.GetFromJsonAsync<ContenuModele>(
                    $"/api/Metadata/modele/{modeleId}/contenu");
                if (jeton != _apercuJeton) return;

                if (contenu != null)
                {
                    var items = new List<string>();
                    foreach (var d in contenu.Dossiers) items.Add($"📁 {d}");
                    foreach (var f in contenu.Fichiers) items.Add($"📄 {f}");

                    if (items.Count > 0)
                    {
                        ContenuDossierCollectionView.ItemsSource = items;
                        ContenuDossierPanel.IsVisible = true;
                    }
                    else
                    {
                        ContenuDossierPanel.IsVisible = false;
                    }

                    _currentFichiers3D = contenu.Fichiers3D;
                    if (_currentFichiers3D.Count > 0)
                    {
                        Fichiers3DCollectionView.ItemsSource = _currentFichiers3D;
                        Fichiers3DPanel.IsVisible = true;
                    }
                    else
                    {
                        Fichiers3DPanel.IsVisible = false;
                    }
                    return;
                }
            }
            catch { /* Panneaux vidés ci-dessous */ }

            ClearContenuPanels();
        }

        private void ClearContenuPanels()
        {
            ContenuDossierCollectionView.ItemsSource = null;
            ContenuDossierPanel.IsVisible = false;
            Fichiers3DCollectionView.ItemsSource = null;
            Fichiers3DPanel.IsVisible = false;
            _currentFichiers3D.Clear();
        }

        /// <summary>
        /// Télécharge et affiche l'image courante via HttpClient.
        /// Utilise ImageSource.FromStream au lieu de ImageSource.FromUri
        /// pour éviter les problèmes de chemins UNC encodés et de cache plateforme.
        /// </summary>
        private async Task DisplayCurrentImageAsync()
        {
            var jeton = _apercuJeton;

            if (_currentImageIndex >= 0 && _currentImageIndex < _currentImages.Count && _httpClient != null)
            {
                var imagePath = _currentImages[_currentImageIndex];
                var encodedPath = Uri.EscapeDataString(imagePath);
                try
                {
                    var response = await _httpClient.GetAsync($"api/Metadata/image?chemin={encodedPath}");
                    if (jeton != _apercuJeton) return;

                    if (response.IsSuccessStatusCode)
                    {
                        var bytes = await response.Content.ReadAsByteArrayAsync();
                        ModeleImage.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
                    }
                    else
                    {
                        ModeleImage.Source = null;
                    }
                }
                catch
                {
                    ModeleImage.Source = null;
                }
                ImageCounterLabel.Text = $"{_currentImageIndex + 1} / {_currentImages.Count}";
            }
            else
            {
                ImageCounterLabel.Text = "";
            }
        }

        private async void OnImagePrecedenteClicked(object sender, EventArgs e)
        {
            if (_currentImages.Count > 0)
            {
                _currentImageIndex--;
                if (_currentImageIndex < 0) _currentImageIndex = _currentImages.Count - 1; // Boucler
                await DisplayCurrentImageAsync();
            }
        }

        private async void OnImageSuivanteClicked(object sender, EventArgs e)
        {
            if (_currentImages.Count > 0)
            {
                _currentImageIndex++;
                if (_currentImageIndex >= _currentImages.Count) _currentImageIndex = 0; // Boucler
                await DisplayCurrentImageAsync();
            }
        }

        // ============================================
        // Gestion Windows : Création de dossiers et ajout de fichiers
        // ============================================

        /// <summary>
        /// Met à jour la visibilité des boutons "Créer le dossier" et "Ajouter des fichiers"
        /// en fonction de l'état des 3 champs de recherche.
        /// </summary>
        private void UpdateWindowsActions()
        {
            if (DeviceInfo.Platform != DevicePlatform.WinUI)
                return;

            var famille = FamilleEntry.Text?.Trim();
            var sujet = SujetEntry.Text?.Trim();
            var modele = ModeleEntry.Text?.Trim();

            bool champsPleins = !string.IsNullOrWhiteSpace(famille)
                             && !string.IsNullOrWhiteSpace(sujet)
                             && !string.IsNullOrWhiteSpace(modele);

            // Téléversement d'un dossier déjà nommé : Famille et Sujet renseignés, Modèle laissé vide.
            // Le nom du dossier choisi deviendra le nom du modèle.
            BtnTeleverserDossier.IsVisible = !string.IsNullOrWhiteSpace(famille)
                                          && !string.IsNullOrWhiteSpace(sujet)
                                          && string.IsNullOrWhiteSpace(modele);

            if (champsPleins)
            {
                // Vérifier si cette combinaison exacte existe dans les données chargées
                var existant = _allModeles.FirstOrDefault(m =>
                    string.Equals(m.Description, modele, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.NomSujet, sujet, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.NomFamille, famille, StringComparison.OrdinalIgnoreCase));

                if (existant != null)
                {
                    // Modèle existant : proposer d'ajouter des fichiers, renommer, ouvrir
                    _modeleCourant = existant;
                    BtnCreerDossier.IsVisible = false;
                    BtnAjouterFichiers.IsVisible = true;
                    BtnRenommerModele.IsVisible = true;
                    BtnOuvrirExplorateur.IsVisible = true;
                }
                else
                {
                    // Nouveau modèle : proposer de créer le dossier
                    _modeleCourant = null;
                    BtnCreerDossier.IsVisible = true;
                    BtnAjouterFichiers.IsVisible = false;
                    BtnRenommerModele.IsVisible = false;
                    BtnOuvrirExplorateur.IsVisible = false;
                }
            }
            else
            {
                _modeleCourant = null;
                BtnCreerDossier.IsVisible = false;
                BtnAjouterFichiers.IsVisible = false;
                BtnRenommerModele.IsVisible = false;
                BtnOuvrirExplorateur.IsVisible = false;
            }
        }

        /// <summary>
        /// Convertit un chemin renvoyé par le serveur en chemin utilisable depuis Windows.
        /// Le serveur tourne dans Docker sur le NAS : ses chemins commencent par « /data »,
        /// qui correspond au partage réseau \\ds923.file4all.fr\Maquette.
        /// Les chemins déjà en UNC sont renvoyés tels quels.
        /// </summary>
        private static string AdapterCheminPourWindows(string chemin)
        {
            if (string.IsNullOrWhiteSpace(chemin))
                return chemin;

            // Normaliser d'abord : le serveur Linux renvoie « /data/... » et non « \data\... »
            var normalise = chemin.Replace('/', '\\');

            if (normalise.StartsWith(@"\data\", StringComparison.OrdinalIgnoreCase)
                || normalise.Equals(@"\data", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\ds923.file4all.fr\Maquette" + normalise.Substring(5);
            }

            return normalise;
        }

        /// <summary>
        /// Ouvre un dossier du NAS dans l'explorateur Windows (le chemin serveur est adapté au passage).
        /// </summary>
        private void OuvrirDansExplorateur(string? cheminServeur)
        {
            if (string.IsNullOrWhiteSpace(cheminServeur)) return;

            var chemin = AdapterCheminPourWindows(cheminServeur);
            LogDebug($"[DEBUG] Chemin dossier demandé : {chemin}");
#if WINDOWS
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", chemin);
            }
            catch (Exception ex)
            {
                LogDebug($"Erreur ouverture explorateur : {ex.Message}");
            }
#endif
        }

        /// <summary>
        /// Appelle le serveur pour créer l'arborescence Famille > Sujet > Modèle sur le NAS
        /// et enregistrer les entités en base de données.
        /// </summary>
        private async void OnCreerDossierClicked(object sender, EventArgs e)
        {
            if (_httpClient == null) return;

            var requete = new CreerModeleRequete
            {
                NomFamille = FamilleEntry.Text?.Trim() ?? "",
                NomSujet = SujetEntry.Text?.Trim() ?? "",
                NomModele = ModeleEntry.Text?.Trim() ?? ""
            };

            try
            {
                var response = await _httpClient.PostAsJsonAsync("/api/Metadata/creerModele", requete);

                if (response.IsSuccessStatusCode)
                {
                    var modeleCree = await response.Content.ReadFromJsonAsync<Modele>();
                    if (modeleCree != null)
                    {
                        var resume = new ModeleResume
                        {
                            ModeleID = modeleCree.ModeleID,
                            Description = requete.NomModele,
                            NomFamille = requete.NomFamille,
                            NomSujet = requete.NomSujet,
                            CheminDossier = modeleCree.CheminDossier
                        };
                        _allModeles.Add(resume);
                        _modeleCourant = resume;
                    }

                    await DisplayAlert("Succès",
                        $"Dossier créé :\n{requete.NomFamille} > {requete.NomSujet} > {requete.NomModele}",
                        "OK");

                    // Ouvre le dossier tout juste créé dans l'explorateur Windows
                    OuvrirDansExplorateur(modeleCree?.CheminDossier);

                    RafraichirEtatInterface();
                }
                else
                {
                    var erreur = await response.Content.ReadAsStringAsync();
                    await DisplayAlert("Erreur", $"Le serveur a répondu : {erreur}", "OK");
                }
            }
            catch (Exception ex)
            {
                await DisplayAlert("Erreur", "Impossible de créer le dossier : " + ex.Message, "OK");
            }
        }

        /// <summary>
        /// Ouvre un sélecteur de fichiers, puis téléverse les fichiers choisis
        /// dans le dossier du modèle courant via l'API serveur.
        /// </summary>
        private async void OnAjouterFichiersClicked(object sender, EventArgs e)
        {
            if (_httpClient == null || _modeleCourant == null) return;

            try
            {
                var resultats = await FilePicker.Default.PickMultipleAsync(new PickOptions
                {
                    PickerTitle = "Sélectionner les fichiers à ajouter au modèle"
                });

                var selection = resultats?.ToList();
                if (selection == null || selection.Count == 0) return;

                var fichiers = selection
                    .OfType<FileResult>()
                    .Where(f => !string.IsNullOrWhiteSpace(f.FullPath) && System.IO.File.Exists(f.FullPath))
                    .Select(f => new FichierACopier(f.FullPath, f.FileName))
                    .ToList();

                if (fichiers.Count == 0)
                {
                    await DisplayAlert("Erreur", "Impossible de lire les fichiers sélectionnés.", "OK");
                    return;
                }

                DefinirEtatCopie(true);
                AfficherProgressionCopie(0, "Préparation...");

                await CopierFichiersVersModeleAsync(
                    _modeleCourant.ModeleID, _modeleCourant.CheminDossier, fichiers);

                LogDebug($"✅ {fichiers.Count} fichier(s) ajouté(s) au modèle « {_modeleCourant.Description} ».");
                await DisplayAlert("Succès",
                    $"{fichiers.Count} fichier(s) ajouté(s) au modèle « {_modeleCourant.Description} ».",
                    "OK");

                // Recharger uniquement la galerie d'images (léger, pas de rechargement complet)
                LoadGalleryForModele(_modeleCourant.Description ?? "");
            }
            catch (Exception ex)
            {
                LogDebug($"❌ Erreur ajout de fichiers : {ex.Message}");
                await DisplayAlert("Erreur", "Impossible d'ajouter les fichiers : " + ex.Message, "OK");
            }
            finally
            {
                DefinirEtatCopie(false);
            }
        }

#if ANDROID
        // ============================================
        // Tactile du viewer 3D (Android)
        // ============================================

        private bool _tactileViewer3DBranche;

        /// <summary>
        /// Permet de faire tourner le modèle au doigt sans que la page ne défile.
        /// La WebView est dans un ScrollView : sur Android, c'est le parent qui capte
        /// le glissement dès qu'il dépasse le seuil de défilement. On lui demande donc
        /// de ne pas intercepter le geste tant que le doigt est sur la zone 3D ;
        /// le reste de la page continue de défiler normalement.
        /// </summary>
        private void BrancherTactileViewer3D()
        {
            if (_tactileViewer3DBranche) return;
            if (Viewer3DWebView.Handler?.PlatformView is not Android.Webkit.WebView natif) return;

            natif.SetOnTouchListener(new ReserverGesteAuViewer3D());
            _tactileViewer3DBranche = true;
        }

        /// <summary>
        /// Réserve le geste tactile à la WebView pendant toute la durée du contact.
        /// </summary>
        private sealed class ReserverGesteAuViewer3D : Java.Lang.Object, Android.Views.View.IOnTouchListener
        {
            public bool OnTouch(Android.Views.View? vue, Android.Views.MotionEvent? evenement)
            {
                if (vue == null || evenement == null) return false;

                switch (evenement.ActionMasked)
                {
                    case Android.Views.MotionEventActions.Down:
                    case Android.Views.MotionEventActions.Move:
                    case Android.Views.MotionEventActions.PointerDown:
                        // Se propage à toute la chaîne de parents, dont le ScrollView.
                        vue.Parent?.RequestDisallowInterceptTouchEvent(true);
                        break;

                    case Android.Views.MotionEventActions.Up:
                    case Android.Views.MotionEventActions.Cancel:
                        vue.Parent?.RequestDisallowInterceptTouchEvent(false);
                        break;
                }

                // false : la WebView traite ensuite l'évènement normalement (rotation, zoom).
                return false;
            }
        }
#endif

        // ============================================
        // Mise à jour automatique de l'application
        // ============================================

        /// <summary>
        /// Vérifie auprès du serveur si une version plus récente de l'application est publiée
        /// sur le NAS, et propose de l'installer le cas échéant.
        /// </summary>
        /// <param name="silencieux">
        /// Vrai lors de la vérification automatique au démarrage : on ne dérange l'utilisateur
        /// que si une mise à jour existe réellement.
        /// </param>
        public async Task VerifierMisesAJourAsync(bool silencieux)
        {
            if (_httpClient == null) return;

            var progression = new Progress<double>(p =>
                AfficherProgressionCopie(p, "Téléchargement de la mise à jour..."));

            try
            {
                if (!silencieux) DefinirEtatCopie(true);

                await UpdateService.VerifierEtProposerAsync(
                    this, _httpClient, silencieux, LogDebug, progression);
            }
            finally
            {
                DefinirEtatCopie(false);
            }
        }

        // ============================================
        // Rafraîchissement global de l'interface
        // ============================================

        /// <summary>
        /// Met à jour d'un coup les boutons d'action (Windows) et le panneau de défilement
        /// des modèles du sujet courant.
        /// </summary>
        private void RafraichirEtatInterface()
        {
            UpdateWindowsActions();
            UpdateModeleNavigation();
        }

        // ============================================
        // Défilement rapide des modèles d'un sujet
        // ============================================

        /// <summary>
        /// Recalcule la liste des modèles parcourables (ceux du sujet, et de la famille si elle est
        /// renseignée) puis met à jour l'étiquette et la visibilité du panneau de défilement.
        /// </summary>
        private void UpdateModeleNavigation()
        {
            var famille = FamilleEntry.Text?.Trim();
            var sujet = SujetEntry.Text?.Trim();
            var modele = ModeleEntry.Text?.Trim();

            if (string.IsNullOrWhiteSpace(sujet))
            {
                _modelesNavigation = new List<ModeleResume>();
                _navIndex = -1;
                ModeleNavPanel.IsVisible = false;
                return;
            }

            var query = _allModeles.Where(m =>
                string.Equals(m.NomSujet, sujet, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(famille))
                query = query.Where(m =>
                    string.Equals(m.NomFamille, famille, StringComparison.OrdinalIgnoreCase));

            _modelesNavigation = query
                .Where(m => !string.IsNullOrEmpty(m.Description))
                .OrderBy(m => m.Description)
                .ToList();

            if (_modelesNavigation.Count == 0)
            {
                _navIndex = -1;
                ModeleNavPanel.IsVisible = false;
                return;
            }

            _navIndex = _modelesNavigation.FindIndex(m =>
                string.Equals(m.Description, modele, StringComparison.OrdinalIgnoreCase));

            ModeleNavPanel.IsVisible = true;
            ModeleNavLabel.Text = _navIndex >= 0
                ? $"{_navIndex + 1} / {_modelesNavigation.Count} — {_modelesNavigation[_navIndex].Description}"
                : $"{_modelesNavigation.Count} modèle(s) — ◀ ▶ pour les parcourir";
        }

        /// <summary>
        /// Passe au modèle suivant (delta = +1) ou précédent (delta = -1) du sujet courant,
        /// en bouclant en fin de liste. L'aperçu (images et contenu) se charge automatiquement,
        /// sans avoir à sélectionner le modèle dans la liste déroulante.
        /// </summary>
        private void NaviguerModele(int delta)
        {
            if (_modelesNavigation.Count == 0) return;

            var index = _navIndex < 0
                ? (delta > 0 ? 0 : _modelesNavigation.Count - 1)
                : (_navIndex + delta + _modelesNavigation.Count) % _modelesNavigation.Count;

            var cible = _modelesNavigation[index];

            // Remplissage programmatique : pas de vidage en cascade ni d'ouverture de la liste
            _majProgrammatique = true;
            ModeleEntry.Text = cible.Description;   // déclenche le chargement de l'aperçu
            _majProgrammatique = false;

            _navIndex = index;
            ModeleNavLabel.Text = $"{index + 1} / {_modelesNavigation.Count} — {cible.Description}";
        }

        private void OnModelePrecedentClicked(object sender, EventArgs e) => NaviguerModele(-1);

        private void OnModeleSuivantClicked(object sender, EventArgs e) => NaviguerModele(1);

        // ============================================
        // Raccourcis clavier (Windows)
        // ============================================

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _pageActive = true;
#if WINDOWS
            BrancherClavierWindows();
#endif
            if (_reprendrePleinEcran)
            {
                _reprendrePleinEcran = false;
                if (!_paysageAuDepart || EstPaysageTelephone) EntrerPleinEcran();
            }
        }

        protected override void OnDisappearing()
        {
            base.OnDisappearing();
            _pageActive = false;
            _reprendrePleinEcran = _pleinEcran && DeviceInfo.Platform == DevicePlatform.Android;
            _paysageAuDepart = EstPaysageTelephone;
            FermerListes();
            QuitterPleinEcran();
        }

#if WINDOWS
        private bool _clavierBranche;

        /// <summary>
        /// Branche les flèches du clavier sur la navigation :
        /// ◀ ▶ changent de modèle, ▲ ▼ font défiler les images du modèle affiché.
        /// </summary>
        private void BrancherClavierWindows()
        {
            if (_clavierBranche) return;

            var window = Application.Current?.Windows.FirstOrDefault();
            if (window?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window fenetre) return;
            if (fenetre.Content is not Microsoft.UI.Xaml.UIElement racine) return;

            racine.PreviewKeyDown += OnClavierWindows;
            _clavierBranche = true;
            LogDebug("⌨ Flèches clavier actives : ◀ ▶ modèle, ▲ ▼ image.");
        }

        private void OnClavierWindows(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (!_pageActive) return;

            if (_pleinEcran)
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    QuitterPleinEcran();
                    e.Handled = true;
                }
                else if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right
                         or Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
                {
                    e.Handled = true;
                }
                return;
            }

            // Ne pas voler les flèches à la saisie de texte (déplacement du curseur dans les champs)
            if (e.OriginalSource is Microsoft.UI.Xaml.Controls.TextBox)
                return;

            if (sender is Microsoft.UI.Xaml.FrameworkElement element
                && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(element.XamlRoot)
                    is Microsoft.UI.Xaml.Controls.TextBox)
                return;

            switch (e.Key)
            {
                case Windows.System.VirtualKey.Left:
                    NaviguerModele(-1);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Right:
                    NaviguerModele(1);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Up:
                    OnImagePrecedenteClicked(this, EventArgs.Empty);
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Down:
                    OnImageSuivanteClicked(this, EventArgs.Empty);
                    e.Handled = true;
                    break;
            }
        }
#endif

        // ============================================
        // Téléversement d'un dossier complet (Windows)
        // ============================================

        /// <summary>
        /// Un fichier à copier : son chemin complet sur le poste et son chemin relatif
        /// à la racine du dossier du modèle (pour recréer les sous-dossiers).
        /// </summary>
        private sealed record FichierACopier(string Complet, string Relatif);

        /// <summary>
        /// Copie un dossier déjà nommé (avec tout son contenu) dans Famille &gt; Sujet.
        /// Le nom du dossier choisi devient le nom du modèle.
        /// </summary>
        private async void OnTeleverserDossierClicked(object sender, EventArgs e)
        {
            string? cheminSource = null;
#if WINDOWS
            try
            {
                cheminSource = await ChoisirDossierWindowsAsync();
            }
            catch (Exception ex)
            {
                await DisplayAlert("Erreur", "Sélection du dossier impossible : " + ex.Message, "OK");
                return;
            }
#endif
            if (string.IsNullOrWhiteSpace(cheminSource)) return;

            await TeleverserDossierAsync(cheminSource);
        }

#if WINDOWS
        /// <summary>
        /// Ouvre le sélecteur de dossier Windows et retourne le chemin choisi (null si annulé).
        /// </summary>
        private static async Task<string?> ChoisirDossierWindowsAsync()
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Desktop;
            picker.FileTypeFilter.Add("*");

            // Le picker WinUI a besoin du handle de la fenêtre pour s'afficher
            var window = Application.Current?.Windows.FirstOrDefault();
            if (window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window mauiWindow)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(mauiWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }

            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
#endif

        // ============================================
        // Glisser-déposer de dossiers (Windows)
        // ============================================

        // Évite qu'un second dépôt ne lance une copie concurrente de la première.
        private bool _televersementEnCours;

        /// <summary>
        /// Survol de la zone de dépôt : accepte les éléments venant de l'Explorateur.
        /// </summary>
        /// <remarks>
        /// MAUI n'accepte d'office que ses propres glisser-déposer internes : pour des
        /// fichiers venant de l'Explorateur Windows, il faut accepter explicitement
        /// l'opération sur l'évènement natif, sinon le curseur reste « interdit ».
        /// </remarks>
        private void OnDossierDragOver(object? sender, DragEventArgs e)
        {
#if WINDOWS
            var natif = e.PlatformArgs?.DragEventArgs;
            // Le dépôt suit la condition du bouton « Téléverser un dossier » : Famille et Sujet
            // renseignés, Modèle vide.
            if (natif == null || _televersementEnCours || !BtnTeleverserDossier.IsVisible
                || !natif.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = Microsoft.Maui.Controls.DataPackageOperation.None;
                return;
            }

            natif.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.AcceptedOperation = Microsoft.Maui.Controls.DataPackageOperation.Copy;

            if (natif.DragUIOverride != null)
            {
                natif.DragUIOverride.Caption = $"Déplacer dans {FamilleEntry.Text?.Trim()} › {SujetEntry.Text?.Trim()}";
                natif.DragUIOverride.IsCaptionVisible = true;
            }

            SurlignerZoneDepot(true);
#endif
        }

        private void OnDossierDragLeave(object? sender, DragEventArgs e) => SurlignerZoneDepot(false);

        /// <summary>
        /// Dépôt d'un ou plusieurs dossiers : chacun est téléversé à la suite, avec
        /// la même confirmation que le bouton « Téléverser un dossier ».
        /// </summary>
        private async void OnDossierDrop(object? sender, DropEventArgs e)
        {
            QuitterPleinEcran();
            SurlignerZoneDepot(false);
#if WINDOWS
            var natif = e.PlatformArgs?.DragEventArgs;
            if (natif == null || _televersementEnCours || !BtnTeleverserDossier.IsVisible) return;
            if (!natif.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;

            e.Handled = true;

            // Le report garde les données du glisser-déposer valides pendant la lecture
            // asynchrone. Il est libéré dès la liste obtenue : le conserver pendant toute
            // la copie figerait l'Explorateur jusqu'à la fin du téléversement.
            List<string> dossiers;
            var report = natif.GetDeferral();
            try
            {
                var elements = await natif.DataView.GetStorageItemsAsync();
                dossiers = elements
                    .Where(el => el.IsOfType(Windows.Storage.StorageItemTypes.Folder))
                    .Select(el => el.Path)
                    .Where(chemin => !string.IsNullOrWhiteSpace(chemin))
                    .ToList();
            }
            catch (Exception ex)
            {
                LogDebug($"❌ Lecture du dépôt impossible : {ex.Message}");
                return;
            }
            finally
            {
                report.Complete();
            }

            if (dossiers.Count == 0)
            {
                await DisplayAlert("Téléverser un dossier",
                    "Déposez un dossier, pas un fichier.\n"
                    + "Pour ajouter des fichiers à un modèle existant, sélectionnez-le puis "
                    + "utilisez « Ajouter des fichiers ».", "OK");
                return;
            }

            if (dossiers.Count > 1)
                LogDebug($"📦 {dossiers.Count} dossiers déposés, téléversement à la suite.");

            foreach (var dossier in dossiers)
                await TeleverserDossierAsync(dossier);
#endif
        }

        /// <summary>
        /// Retour visuel : la zone de dépôt n'apparaît que pendant le survol d'un glisser-déposer.
        /// </summary>
        private void SurlignerZoneDepot(bool actif)
        {
            ZoneDepotDossier.IsVisible = actif;
        }

        /// <summary>
        /// Crée (ou retrouve) le modèle correspondant au dossier choisi, puis y copie
        /// l'intégralité de son contenu en conservant l'arborescence des sous-dossiers.
        /// </summary>
        private async Task TeleverserDossierAsync(string cheminSource)
        {
            if (_televersementEnCours) return;
            _televersementEnCours = true;
            try
            {
                await TeleverserDossierInterneAsync(cheminSource);
            }
            finally
            {
                _televersementEnCours = false;
            }
        }

        private async Task TeleverserDossierInterneAsync(string cheminSource)
        {
            if (_httpClient == null) return;

            var famille = FamilleEntry.Text?.Trim() ?? "";
            var sujet = SujetEntry.Text?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(famille) || string.IsNullOrWhiteSpace(sujet))
            {
                await DisplayAlert("Erreur", "Renseignez d'abord la Famille et le Sujet.", "OK");
                return;
            }

            // Le dossier est déjà nommé : son nom devient le nom du modèle
            var nomModele = new System.IO.DirectoryInfo(cheminSource.TrimEnd('\\', '/')).Name;
            if (string.IsNullOrWhiteSpace(nomModele))
            {
                await DisplayAlert("Erreur", "Impossible de déterminer le nom du dossier choisi.", "OK");
                return;
            }

            // Inventaire du dossier source (fichiers + sous-dossiers)
            List<FichierACopier> fichiers;
            long tailleTotale = 0;
            try
            {
                fichiers = System.IO.Directory
                    .EnumerateFiles(cheminSource, "*", System.IO.SearchOption.AllDirectories)
                    .Select(f => new FichierACopier(
                        f, System.IO.Path.GetRelativePath(cheminSource, f).Replace('\\', '/')))
                    .ToList();

                foreach (var f in fichiers)
                    tailleTotale += new System.IO.FileInfo(f.Complet).Length;
            }
            catch (Exception ex)
            {
                await DisplayAlert("Erreur", "Lecture du dossier impossible : " + ex.Message, "OK");
                return;
            }

            if (fichiers.Count == 0)
            {
                await DisplayAlert("Dossier vide", "Le dossier sélectionné ne contient aucun fichier.", "OK");
                return;
            }

            // Ce modèle existe-t-il déjà dans cette Famille > Sujet ?
            var existant = _allModeles.FirstOrDefault(m =>
                string.Equals(m.Description, nomModele, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.NomSujet, sujet, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.NomFamille, famille, StringComparison.OrdinalIgnoreCase));

            var tailleMo = tailleTotale / (1024.0 * 1024.0);

            // Le téléversement est un déplacement : la confirmation doit dire sans ambiguïté
            // ce qu'il adviendra du dossier d'origine, et si c'est récupérable ou non.
            var sortSource = EstCheminReseau(cheminSource)
                ? "⚠ Le dossier d'origine sera SUPPRIMÉ DÉFINITIVEMENT une fois la copie vérifiée "
                  + "(dossier réseau : pas de Corbeille)."
                : "Le dossier d'origine sera envoyé à la Corbeille une fois la copie vérifiée.";

            var question = existant == null
                ? $"Déplacer « {nomModele} »\n({fichiers.Count} fichier(s), {tailleMo:F1} Mo)\n\n"
                  + $"vers {famille} > {sujet} ?\n\n{sortSource}"
                : $"Le modèle « {nomModele} » existe déjà dans {famille} > {sujet}.\n\n"
                  + $"Y déplacer le contenu ({fichiers.Count} fichier(s), {tailleMo:F1} Mo) ?\n"
                  + $"Les fichiers portant le même nom seront remplacés.\n\n{sortSource}";

            if (!await DisplayAlert("Déplacer un dossier", question, "Déplacer", "Annuler"))
                return;

            try
            {
                DefinirEtatCopie(true);
                AfficherProgressionCopie(0, "Préparation...");

                // 1. Créer le modèle côté serveur (dossier sur le NAS + entrées en base)
                int modeleId;
                string? cheminDistant;

                if (existant != null)
                {
                    modeleId = existant.ModeleID;
                    cheminDistant = existant.CheminDossier;
                    LogDebug($"📁 Fusion dans le modèle existant « {nomModele} » (ID={modeleId})");
                }
                else
                {
                    var requete = new CreerModeleRequete
                    {
                        NomFamille = famille,
                        NomSujet = sujet,
                        NomModele = nomModele
                    };

                    var reponse = await _httpClient.PostAsJsonAsync("/api/Metadata/creerModele", requete);
                    if (!reponse.IsSuccessStatusCode)
                    {
                        var erreur = await reponse.Content.ReadAsStringAsync();
                        await DisplayAlert("Erreur", $"Création du modèle refusée : {erreur}", "OK");
                        return;
                    }

                    var modeleCree = await reponse.Content.ReadFromJsonAsync<Modele>();
                    if (modeleCree == null)
                    {
                        await DisplayAlert("Erreur", "Réponse inattendue du serveur lors de la création.", "OK");
                        return;
                    }

                    modeleId = modeleCree.ModeleID;
                    cheminDistant = modeleCree.CheminDossier;
                    LogDebug($"📁 Modèle créé : {famille} > {sujet} > {nomModele} (ID={modeleId})");
                }

                // 2. Copier tout le contenu du dossier
                var copie = await CopierFichiersVersModeleAsync(modeleId, cheminDistant, fichiers);

                // 3. Déplacement : supprimer la source, uniquement si la copie est vérifiée.
                //    Une exception plus haut (copie interrompue) saute cette étape : la
                //    source n'est jamais touchée tant que tout n'est pas arrivé.
                var bilanSource = await FinaliserDeplacementAsync(cheminSource, fichiers, copie);

                // 4. Rafraîchir les listes et sélectionner le modèle importé
                await RafraichirModelesAsync();
                _majProgrammatique = true;
                ModeleEntry.Text = nomModele;
                _majProgrammatique = false;
                RafraichirEtatInterface();

                LogDebug($"✅ Dossier « {nomModele} » déplacé ({fichiers.Count} fichier(s), {tailleMo:F1} Mo).");
                await DisplayAlert("Succès",
                    $"« {nomModele} » a été déplacé dans {famille} > {sujet}.\n"
                    + $"{fichiers.Count} fichier(s), {tailleMo:F1} Mo.\n\n{bilanSource}",
                    "OK");
            }
            catch (Exception ex)
            {
                LogDebug($"❌ Erreur téléversement : {ex.Message}");
                await DisplayAlert("Erreur", "Le téléversement a échoué : " + ex.Message, "OK");
            }
            finally
            {
                DefinirEtatCopie(false);
            }
        }

        /// <summary>
        /// Copie une liste de fichiers dans le dossier d'un modèle, puis demande au serveur
        /// de réindexer les images. Deux voies possibles :
        /// 1. copie réseau directe vers le partage du NAS (rapide, sans limite de taille) ;
        /// 2. sinon envoi HTTP par lots via l'API (fonctionne depuis n'importe quel poste).
        /// </summary>
        /// <summary>
        /// Voie empruntée par une copie : conditionne la manière de la vérifier avant de
        /// supprimer la source lors d'un déplacement.
        /// </summary>
        /// <param name="ParReseauDirect">Vrai si les fichiers ont été écrits directement sur le partage du NAS.</param>
        /// <param name="Destination">Dossier de destination vu depuis ce poste (copie directe uniquement).</param>
        private sealed record ResultatCopie(bool ParReseauDirect, string? Destination);

        private async Task<ResultatCopie> CopierFichiersVersModeleAsync(
            int modeleId, string? cheminDistant, List<FichierACopier> fichiers)
        {
            long tailleTotale = 0;
            foreach (var f in fichiers)
            {
                try { tailleTotale += new System.IO.FileInfo(f.Complet).Length; }
                catch { /* Taille indisponible : sans importance pour la progression */ }
            }

            var destinationReseau = string.IsNullOrWhiteSpace(cheminDistant)
                ? null
                : AdapterCheminPourWindows(cheminDistant);

            bool copieFaite = false;

            if (!string.IsNullOrWhiteSpace(destinationReseau)
                && System.IO.Directory.Exists(destinationReseau))
            {
                try
                {
                    LogDebug($"📤 Copie réseau directe vers {destinationReseau}");
                    await CopierFichiersReseauAsync(destinationReseau, fichiers);
                    copieFaite = true;
                }
                catch (Exception ex)
                {
                    LogDebug($"⚠ Copie réseau impossible ({ex.Message}) — envoi via l'API à la place.");
                }
            }

            if (!copieFaite)
            {
                LogDebug("📤 Envoi des fichiers via l'API...");
                await TeleverserFichiersHttpAsync(modeleId, fichiers, tailleTotale);
            }

            // Le serveur doit réindexer les images (indispensable après une copie réseau directe)
            AfficherProgressionCopie(1, "Réindexation des images...");
            try
            {
                var reindex = await _httpClient!.PostAsync($"/api/Metadata/reindexerModele/{modeleId}", null);
                if (!reindex.IsSuccessStatusCode)
                    LogDebug($"⚠ Réindexation refusée par le serveur ({(int)reindex.StatusCode}).");
            }
            catch (Exception ex)
            {
                LogDebug($"⚠ Réindexation impossible : {ex.Message}");
            }

            return new ResultatCopie(copieFaite, copieFaite ? destinationReseau : null);
        }

        // ============================================
        // Déplacement : suppression de la source après copie vérifiée
        // ============================================

        /// <summary>
        /// Indique si un chemin désigne un emplacement réseau (UNC ou lecteur réseau mappé).
        /// Un dossier réseau n'a pas de Corbeille : sa suppression est définitive.
        /// </summary>
        private static bool EstCheminReseau(string chemin)
        {
            if (chemin.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            try
            {
                var racine = System.IO.Path.GetPathRoot(chemin);
                return !string.IsNullOrEmpty(racine)
                       && new System.IO.DriveInfo(racine).DriveType == System.IO.DriveType.Network;
            }
            catch
            {
                return true;   // doute : on traite comme réseau, donc sans suppression silencieuse
            }
        }

        /// <summary>
        /// Refuse de supprimer une racine de lecteur ou un dossier personnel de Windows
        /// (Bureau, Documents, Téléchargements...) : glisser par erreur le Bureau entier
        /// ne doit jamais le vider.
        /// </summary>
        private static string? RaisonDossierProtege(string chemin)
        {
            var normalise = System.IO.Path.GetFullPath(chemin).TrimEnd('\\', '/');

            var racine = System.IO.Path.GetPathRoot(normalise)?.TrimEnd('\\', '/');
            if (string.Equals(normalise, racine, StringComparison.OrdinalIgnoreCase))
                return "c'est la racine d'un lecteur";

            var profil = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var proteges = new[]
            {
                profil,
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                System.IO.Path.Combine(profil, "Downloads"),
                System.IO.Path.Combine(profil, "OneDrive"),
            };

            return proteges
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Any(p => string.Equals(p.TrimEnd('\\', '/'), normalise, StringComparison.OrdinalIgnoreCase))
                ? "c'est un dossier personnel de Windows"
                : null;
        }

        /// <summary>
        /// Vérifie que la copie est complète puis supprime le dossier d'origine.
        /// Renvoie le message à afficher à l'utilisateur, qu'il y ait suppression ou non.
        /// </summary>
        /// <remarks>
        /// Aucune suppression sans preuve que tout est arrivé à destination :
        /// <list type="bullet">
        /// <item>copie directe : chaque fichier est relu sur le NAS et sa taille comparée ;</item>
        /// <item>copie directe : un fichier témoin écrit dans la destination ne doit pas être
        /// visible depuis la source — sinon source et destination sont le même dossier
        /// (sous deux noms différents, ex. P:\ et \\ds923\Maquette) et supprimer la source
        /// effacerait le modèle qu'on vient de créer ;</item>
        /// <item>envoi par l'API : chaque lot a été confirmé par le serveur, mais la
        /// destination n'étant pas accessible pour vérification, une source réseau est
        /// conservée par prudence.</item>
        /// </list>
        /// Sur un disque local, la source part à la Corbeille (récupérable). Sur un dossier
        /// réseau, sans Corbeille, la suppression est définitive — l'utilisateur en a été
        /// averti dans la confirmation.
        /// </remarks>
        private async Task<string> FinaliserDeplacementAsync(
            string cheminSource, List<FichierACopier> fichiers, ResultatCopie copie)
        {
            string Conserve(string raison)
            {
                LogDebug($"🛑 Dossier d'origine conservé : {raison}");
                return $"Le dossier d'origine a été conservé : {raison}.";
            }

            var protege = RaisonDossierProtege(cheminSource);
            if (protege != null) return Conserve(protege);

            var sourceReseau = EstCheminReseau(cheminSource);

            if (copie.ParReseauDirect && !string.IsNullOrWhiteSpace(copie.Destination))
            {
                AfficherProgressionCopie(1, "Vérification de la copie...");

                var destination = copie.Destination;
                var ecart = await Task.Run(() =>
                {
                    foreach (var f in fichiers)
                    {
                        var cible = System.IO.Path.Combine(destination, f.Relatif.Replace('/', '\\'));
                        var infoCible = new System.IO.FileInfo(cible);
                        if (!infoCible.Exists)
                            return $"{f.Relatif} est absent de la destination";
                        if (infoCible.Length != new System.IO.FileInfo(f.Complet).Length)
                            return $"{f.Relatif} n'a pas la même taille à destination";
                    }
                    return null;
                });
                if (ecart != null) return Conserve(ecart);

                var memeDossier = await Task.Run(() =>
                {
                    var temoin = ".stlexplorer-verif-" + Guid.NewGuid().ToString("N");
                    var cheminTemoin = System.IO.Path.Combine(destination, temoin);
                    System.IO.File.WriteAllText(cheminTemoin, "");
                    try
                    {
                        return System.IO.Directory
                            .EnumerateFiles(cheminSource, temoin, System.IO.SearchOption.AllDirectories)
                            .Any();
                    }
                    finally
                    {
                        try { System.IO.File.Delete(cheminTemoin); } catch { /* sans conséquence */ }
                    }
                });
                if (memeDossier)
                    return Conserve("la source et la destination sont le même dossier");
            }
            else if (sourceReseau)
            {
                return Conserve("copie passée par l'API, destination non vérifiable depuis ce poste");
            }

            AfficherProgressionCopie(1, "Suppression du dossier d'origine...");
            try
            {
                if (sourceReseau)
                {
                    await Task.Run(() => System.IO.Directory.Delete(cheminSource, recursive: true));
                    LogDebug($"🗑 Dossier d'origine supprimé : {cheminSource}");
                    return "Le dossier d'origine a été supprimé (dossier réseau, sans Corbeille).";
                }

#if WINDOWS
                var envoye = await Task.Run(() => EnvoyerALaCorbeille(cheminSource));
                if (!envoye || System.IO.Directory.Exists(cheminSource))
                    return Conserve("l'envoi à la Corbeille a échoué");

                LogDebug($"🗑 Dossier d'origine envoyé à la Corbeille : {cheminSource}");
                return "Le dossier d'origine a été envoyé à la Corbeille.";
#else
                return Conserve("suppression disponible uniquement sous Windows");
#endif
            }
            catch (Exception ex)
            {
                return Conserve($"suppression impossible ({ex.Message})");
            }
        }

#if WINDOWS
        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential,
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct OperationFichierShell
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string? pTo;
            public ushort fFlags;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string? lpszProgressTitle;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHFileOperation(ref OperationFichierShell operation);

        /// <summary>
        /// Envoie un dossier à la Corbeille de Windows (récupérable), sans boîte de dialogue.
        /// </summary>
        private static bool EnvoyerALaCorbeille(string chemin)
        {
            const uint FO_DELETE = 0x0003;
            const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010,
                         FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400;

            var operation = new OperationFichierShell
            {
                wFunc = FO_DELETE,
                // L'API attend une liste de chemins terminée par un double caractère nul.
                pFrom = System.IO.Path.GetFullPath(chemin).TrimEnd('\\') + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
            };

            return SHFileOperation(ref operation) == 0 && !operation.fAnyOperationsAborted;
        }
#endif

        /// <summary>
        /// Copie les fichiers directement sur le partage réseau du NAS, en recréant les
        /// sous-dossiers. Exécutée hors du thread d'interface pour ne pas figer l'application.
        /// </summary>
        private Task CopierFichiersReseauAsync(string destination, List<FichierACopier> fichiers)
        {
            return Task.Run(() =>
            {
                int copies = 0;
                foreach (var fichier in fichiers)
                {
                    var cible = System.IO.Path.Combine(destination, fichier.Relatif.Replace('/', '\\'));
                    var dossierCible = System.IO.Path.GetDirectoryName(cible);
                    if (!string.IsNullOrEmpty(dossierCible))
                        System.IO.Directory.CreateDirectory(dossierCible);

                    System.IO.File.Copy(fichier.Complet, cible, overwrite: true);
                    copies++;

                    if (copies % 5 == 0 || copies == fichiers.Count)
                        AfficherProgressionCopie((double)copies / fichiers.Count,
                            $"Copie {copies}/{fichiers.Count} — {System.IO.Path.GetFileName(fichier.Complet)}");
                }
            });
        }

        /// <summary>
        /// Envoie les fichiers à l'API par lots (≈ 64 Mo ou 40 fichiers par requête) en
        /// transmettant le chemin relatif de chacun, pour que le serveur recrée l'arborescence.
        /// </summary>
        private async Task TeleverserFichiersHttpAsync(
            int modeleId, List<FichierACopier> fichiers, long tailleTotale)
        {
            var client = ObtenirClientUpload()
                ?? throw new InvalidOperationException("Client HTTP non initialisé.");

            const long tailleLotMax = 64L * 1024 * 1024;   // 64 Mo par requête
            const int fichiersParLotMax = 40;

            var lot = new List<FichierACopier>();
            long tailleLot = 0;
            long envoye = 0;

            async Task EnvoyerLotAsync()
            {
                if (lot.Count == 0) return;

                using var contenu = new MultipartFormDataContent();
                var flux = new List<System.IO.Stream>();
                try
                {
                    foreach (var fichier in lot)
                    {
                        var stream = System.IO.File.OpenRead(fichier.Complet);
                        flux.Add(stream);

                        var streamContent = new StreamContent(stream);
                        streamContent.Headers.ContentType =
                            new MediaTypeHeaderValue("application/octet-stream");

                        contenu.Add(streamContent, "fichiers", System.IO.Path.GetFileName(fichier.Complet));
                        contenu.Add(new StringContent(fichier.Relatif, System.Text.Encoding.UTF8),
                                    "cheminsRelatifs");
                    }

                    var reponse = await client.PostAsync($"/api/Metadata/uploadDossier/{modeleId}", contenu);
                    if (!reponse.IsSuccessStatusCode)
                    {
                        var erreur = await reponse.Content.ReadAsStringAsync();
                        throw new Exception($"le serveur a répondu {(int)reponse.StatusCode} : {erreur}");
                    }
                }
                finally
                {
                    foreach (var s in flux) s.Dispose();
                }

                envoye += tailleLot;
                AfficherProgressionCopie(
                    tailleTotale > 0 ? (double)envoye / tailleTotale : 1,
                    $"Envoi {envoye / (1024.0 * 1024.0):F0} Mo / {tailleTotale / (1024.0 * 1024.0):F0} Mo");

                lot.Clear();
                tailleLot = 0;
            }

            foreach (var fichier in fichiers)
            {
                long taille;
                try { taille = new System.IO.FileInfo(fichier.Complet).Length; }
                catch { taille = 0; }

                if (lot.Count > 0 && (lot.Count >= fichiersParLotMax || tailleLot + taille > tailleLotMax))
                    await EnvoyerLotAsync();

                lot.Add(fichier);
                tailleLot += taille;
            }

            await EnvoyerLotAsync();
        }

        /// <summary>
        /// Client HTTP dédié aux envois de fichiers : le timeout de 30 s du client principal
        /// est bien trop court pour de gros fichiers 3D.
        /// </summary>
        private HttpClient? ObtenirClientUpload()
        {
            if (_uploadHttpClient != null) return _uploadHttpClient;
            if (_httpClient?.BaseAddress == null) return null;

            _uploadHttpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = _httpClient.BaseAddress,
                Timeout = TimeSpan.FromMinutes(30)
            };
            return _uploadHttpClient;
        }

        /// <summary>
        /// Active ou désactive les boutons pendant une copie et affiche la barre de progression dédiée.
        /// </summary>
        private void DefinirEtatCopie(bool enCours)
        {
            UploadProgressPanel.IsVisible = enCours;
            BtnTeleverserDossier.IsEnabled = !enCours;
            BtnCreerDossier.IsEnabled = !enCours;
            BtnAjouterFichiers.IsEnabled = !enCours;
            BtnRenommerModele.IsEnabled = !enCours;
            BtnActualiserBase.IsEnabled = !enCours;

            if (!enCours)
            {
                UploadProgressBar.Progress = 0;
                UploadPhaseLabel.Text = "";
                UploadPercentLabel.Text = "";
            }
        }

        /// <summary>
        /// Met à jour la barre de progression de la copie (0 → 1).
        /// Peut être appelée depuis un thread de fond.
        /// </summary>
        private void AfficherProgressionCopie(double progression, string phase)
        {
            var valeur = Math.Clamp(progression, 0, 1);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                UploadProgressPanel.IsVisible = true;
                UploadProgressBar.Progress = valeur;
                UploadPhaseLabel.Text = phase;
                UploadPercentLabel.Text = $"{(int)(valeur * 100)}%";
            });
        }

        // ============================================
        // Boutons de vidage (croix ✕)
        // ============================================
        private void OnFamilleClearClicked(object sender, EventArgs e)
        {
            FamilleEntry.Text = "";
            if (!FamilleEntry.IsFocused) FamilleListContainer.IsVisible = false;
            ClearContenuPanels();
            RetourAuxImages();
        }

        private void OnSujetClearClicked(object sender, EventArgs e)
        {
            SujetEntry.Text = "";
            if (!SujetEntry.IsFocused) SujetListContainer.IsVisible = false;
            ClearContenuPanels();
            RetourAuxImages();
        }

        private void OnModeleClearClicked(object sender, EventArgs e)
        {
            ModeleEntry.Text = "";
            if (!ModeleEntry.IsFocused) ModeleListContainer.IsVisible = false;
            ClearContenuPanels();
            RetourAuxImages();
        }

        // ============================================
        // Agrandissement de l'image (overlay plein écran)
        // ============================================
        private void OnImageTapped(object sender, TappedEventArgs e)
        {
            if (ModeleImage.Source != null)
            {
                EnlargedImage.Source = ModeleImage.Source;
                ImageOverlay.IsVisible = true;
            }
        }

        private void OnImageOverlayTapped(object sender, TappedEventArgs e)
        {
            ImageOverlay.IsVisible = false;
        }

        // ============================================
        // Viewer 3D (WebView + Three.js)
        // ============================================
        private async void OnFichier3DSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.CurrentSelection.FirstOrDefault() is not Fichier3D fichier) return;
            Fichiers3DCollectionView.SelectedItem = null;

            if (_httpClient == null || _modeleCourant == null) return;

            await ShowViewer3D(fichier);
        }

        private async Task ShowViewer3D(Fichier3D fichier)
        {
            if (_httpClient == null || _modeleCourant == null) return;

            var ext = System.IO.Path.GetExtension(fichier.Nom).ToLowerInvariant();
            if (ext != ".stl" && ext != ".obj" && ext != ".3mf")
            {
                await DisplayAlert("Info",
                    $"L'aperçu 3D n'est disponible que pour les fichiers STL, OBJ et 3MF.\n(Fichier : {fichier.Nom})",
                    "OK");
                return;
            }

            // Construire l'URL du fichier 3D
            var encodedNom = Uri.EscapeDataString(fichier.Nom);
            var url = $"{_httpClient.BaseAddress}api/Metadata/modele/{_modeleCourant.ModeleID}/fichier3d?nom={encodedNom}";
            if (!string.IsNullOrEmpty(fichier.NomArchive))
                url += $"&archive={Uri.EscapeDataString(fichier.NomArchive)}";

            // Basculer l'affichage AVANT de charger la page : sur Android, une WebView
            // masquée est en Visibility.Gone, donc de taille 0. La page se chargerait
            // alors avec window.innerWidth/innerHeight à 0, ce qui donne un canvas 3D
            // vide même une fois la WebView affichée.
            ModeleImage.IsVisible = false;
            Viewer3DWebView.IsVisible = true;
            ImageNavPanel.IsVisible = false;
            ActualiserBoutonsViewer();
            if (EstPaysageTelephone) EntrerPleinEcran();

#if ANDROID
            // Le handler natif peut n'exister qu'une fois la WebView affichée.
            BrancherTactileViewer3D();
#endif

            // Charger le viewer si pas encore fait
            if (!_viewer3DVisible)
            {
                // Le paramètre ?v= empêche la WebView de resservir une version en cache
                // du viewer après une mise à jour du serveur (une seule fois par session).
                var viewerUrl = $"{_httpClient.BaseAddress}viewer3d.html?v={_sessionCacheBuster}";
                LogDebug($"🧊 Ouverture du viewer 3D : {viewerUrl}");
                _viewer3DLignesLues = 0;

                var tcs = new TaskCompletionSource<bool>();
                void OnNavigated(object? s, WebNavigatedEventArgs args)
                {
                    Viewer3DWebView.Navigated -= OnNavigated;
                    if (args.Result != WebNavigationResult.Success)
                        LogDebug($"⚠ Chargement du viewer 3D : {args.Result}");
                    tcs.TrySetResult(true);
                }
                Viewer3DWebView.Navigated += OnNavigated;
                Viewer3DWebView.Source = viewerUrl;

                // Attendre le chargement (timeout 10s)
                await Task.WhenAny(tcs.Task, Task.Delay(10000));
            }

            _viewer3DVisible = true;

            // Appeler le JS pour charger le modèle
            var js = $"window.loadModel('{url.Replace("'", "\\'")}', '{ext}');";
            await Viewer3DWebView.EvaluateJavaScriptAsync(js);

            // Récupérer le journal interne du viewer (une lecture rapide puis une plus
            // tardive, le temps qu'un gros fichier 3D finisse de se télécharger).
            _ = LireJournalViewer3DAsync(2000);
            _ = LireJournalViewer3DAsync(8000);
        }

        /// <summary>
        /// Lit le journal interne de viewer3d.html (window.__lireLog) et recopie les
        /// nouvelles lignes dans le journal de debug de l'application. C'est le seul
        /// moyen de savoir ce qui se passe dans la WebView, notamment sur Android.
        /// </summary>
        private async Task LireJournalViewer3DAsync(int delaiMs)
        {
            await Task.Delay(delaiMs);

            try
            {
                var brut = await Viewer3DWebView.EvaluateJavaScriptAsync(
                    "window.__lireLog ? window.__lireLog() : ''");

                var texte = DecoderResultatJs(brut);
                if (string.IsNullOrWhiteSpace(texte))
                {
                    if (_viewer3DLignesLues == 0)
                        LogDebug("⚠ [Viewer3D] Aucun journal : le script de la page ne s'est pas exécuté.");
                    return;
                }

                var lignes = texte.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                for (int i = _viewer3DLignesLues; i < lignes.Length; i++)
                    LogDebug($"🧊 [Viewer3D] {lignes[i]}");

                if (lignes.Length > _viewer3DLignesLues)
                    _viewer3DLignesLues = lignes.Length;
            }
            catch (Exception ex)
            {
                LogDebug($"⚠ Lecture du journal du viewer 3D impossible : {ex.Message}");
            }
        }

        /// <summary>
        /// Décode la valeur renvoyée par EvaluateJavaScriptAsync : une chaîne JSON
        /// (entourée de guillemets, avec \n et \" échappés).
        /// </summary>
        private static string DecoderResultatJs(string? brut)
        {
            if (string.IsNullOrEmpty(brut) || brut == "null") return "";

            var texte = brut;
            if (texte.Length >= 2 && texte.StartsWith('"') && texte.EndsWith('"'))
                texte = texte.Substring(1, texte.Length - 2);

            return texte.Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        private void RetourAuxImages()
        {
            QuitterPleinEcran();
            if (!_viewer3DVisible) return;
            Viewer3DWebView.IsVisible = false;
            ModeleImage.IsVisible = true;
            ImageNavPanel.IsVisible = true;
            BtnRetourImages.IsVisible = false;
            BtnPleinEcran.IsVisible = false;
            _viewer3DVisible = false;
        }

        private void OnRetourImagesClicked(object sender, EventArgs e)
        {
            RetourAuxImages();
        }

        // ============================================
        // Renommage du modèle (Windows)
        // ============================================
        private async void OnRenommerModeleClicked(object sender, EventArgs e)
        {
            if (_httpClient == null || _modeleCourant == null) return;

            var nouveauNom = await DisplayPromptAsync(
                "Renommer le modèle",
                "Nouveau nom du dossier :",
                initialValue: _modeleCourant.Description ?? "",
                accept: "Renommer",
                cancel: "Annuler");

            if (string.IsNullOrWhiteSpace(nouveauNom)) return;
            if (nouveauNom.Trim() == _modeleCourant.Description) return;

            try
            {
                var requete = new RenommerModeleRequete { NouveauNom = nouveauNom.Trim() };
                var response = await _httpClient.PutAsJsonAsync(
                    $"/api/Metadata/renommerModele/{_modeleCourant.ModeleID}", requete);

                if (response.IsSuccessStatusCode)
                {
                    _modeleCourant.Description = nouveauNom.Trim();
                    _majProgrammatique = true;
                    ModeleEntry.Text = nouveauNom.Trim();
                    _majProgrammatique = false;

                    UpdateModeles();
                    await DisplayAlert("Succès", $"Modèle renommé en « {nouveauNom.Trim()} ».", "OK");
                }
                else
                {
                    var erreur = await response.Content.ReadAsStringAsync();
                    await DisplayAlert("Erreur", $"Le serveur a répondu : {erreur}", "OK");
                }
            }
            catch (Exception ex)
            {
                await DisplayAlert("Erreur", "Impossible de renommer : " + ex.Message, "OK");
            }
        }

        // ============================================
        // Ouvrir le dossier dans l'explorateur (Windows)
        // ============================================
        private void OnOuvrirExplorateurClicked(object sender, EventArgs e)
        {
            if (_modeleCourant == null) return;
            OuvrirDansExplorateur(_modeleCourant.CheminDossier);
        }

        // ============================================
        // Navigation vers la page de configuration
        // ============================================
        private async void OnConfigClicked(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new ConfigPage(_httpClient));
        }

        private async void OnActualiserBaseClicked(object sender, EventArgs e)
        {
            if (_httpClient == null)
            {
                await DisplayAlert("Erreur", "Client HTTP non initialisé.", "OK");
                return;
            }
            try
            {
                BtnActualiserBase.IsEnabled = false;
               LogDebug("🔄 Demande d'actualisation de la base...");
                var response = await _httpClient.PostAsync("/api/Metadata/refreshAll", null);
                if (response.IsSuccessStatusCode)
                {
                   LogDebug("✅ Synchronisation lancée en tâche de fond.");
                   await DisplayAlert("Succès",
                       "Synchronisation lancée en tâche de fond.\nLa barre de progression s'affichera automatiquement.",
                       "OK");
               }
               else if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
               {
                   LogDebug("ℹ Un scan est déjà en cours.");
                   await DisplayAlert("Info",
                       "Un scan est déjà en cours. Patientez, la barre de progression affiche l'avancement.",
                       "OK");
                }
                else
                {
                    var erreur = await response.Content.ReadAsStringAsync();
                   LogDebug($"❌ Erreur serveur ({(int)response.StatusCode}) : {erreur}");
                    await DisplayAlert("Erreur", $"Le serveur a répondu : {erreur}", "OK");
                }
            }
            catch (Exception ex)
            {
               LogDebug($"❌ Erreur réseau : {ex.Message}");
                await DisplayAlert("Erreur", "Impossible d'actualiser la base : " + ex.Message, "OK");
            }
            finally
            {
                BtnActualiserBase.IsEnabled = true;
            }
        }
    }
}
