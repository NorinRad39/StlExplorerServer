using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using StlExplorerServer.Services;
using StlExplorerServer.Services.Preparation;
using ClassLibStlExploServ;
using System;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace StlExplorerServer.Controllers
{
    /// <summary>
    /// Contrôleur d'API pour gérer les requêtes HTTP liées aux métadonnées des modèles STL.
    /// </summary>
    /// <remarks>
    /// Dans une architecture Web API, un contrôleur agit comme le point d'entrée. 
    /// Il intercepte les requêtes provenant d'un client (comme un navigateur ou une application frontend), 
    /// fait appel à un service pour traiter la logique métier, puis renvoie une réponse HTTP (200 OK, 500 Erreur, etc.).
    /// 
    /// L'attribut <c>[ApiController]</c> active des comportements spécifiques aux API, comme la validation automatique 
    /// des modèles et la liaison de données simplifiée.
    /// L'attribut <c>[Route("api/[controller]")]</c> indique que l'URL pour accéder à ce contrôleur 
    /// commencera par "api/Metadata" ("Metadata" étant le nom de la classe sans "Controller").
    /// </remarks>
    [ApiController]
    [Route("api/[controller]")]
    public class MetadataController : ControllerBase
    {
        private readonly IFolderScannerService folderScannerService;
        private readonly ILogger<MetadataController> logger;
        private readonly BackgroundScannerHostedService backgroundScanner;

        public MetadataController(
            IFolderScannerService folderScannerService,
            ILogger<MetadataController> logger,
            BackgroundScannerHostedService backgroundScanner)
        {
            this.folderScannerService = folderScannerService;
            this.logger = logger;
            this.backgroundScanner = backgroundScanner;
        }

        #region Points de Terminaison (Endpoints)

        /// <summary>
        /// Déclenche le scan de tous les dossiers racines définis dans le fichier de configuration appsettings.json.
        /// </summary>
        /// <returns>
        /// Un objet <see cref="IActionResult"/> représentant le résultat de l'opération.
        /// </returns>
        [HttpPost("scanAll")]
        public IActionResult ScanAllConfiguredFolders([FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            logger.LogInformation("Requête reçue pour scanner tous les dossiers configurés.");

            try
            {
                var roots = configuration.GetSection("ScannerSettings:RootDirectories").Get<string[]>();

                if (roots == null || roots.Length == 0)
                {
                    logger.LogWarning("Aucun dossier racine configuré dans appsettings.json.");
                    return BadRequest("No root directories configured.");
                }

                foreach (var path in roots)
                {
                    logger.LogInformation("Début du scan pour le dossier configuré : {Path}", path);
                    folderScannerService.ScanFolder(path);
                }

                logger.LogInformation("Tous les dossiers configurés ont été scannés avec succès.");
                return Ok("All configured folders scanned successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur interne du serveur lors du scan des dossiers configurés.");
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }

        /// <summary>
        /// Lance la synchronisation complète (ajout, suppression, modification) en tâche de fond
        /// via le service hébergé (scope DI sécurisé).
        /// </summary>
        [HttpPost("refreshAll")]
        public async Task<IActionResult> RefreshAllConfiguredFolders()
        {
            var lance = await backgroundScanner.LancerSynchronisationAsync();
            if (lance)
                return Ok("Synchronisation lancée en tâche de fond.");
            else
                return Conflict("Un scan ou une synchronisation est déjà en cours.");
        }

        /// <summary>
        /// Lance la synchronisation intelligente (scan complet sur nouveaux dossiers racines, mise à jour sur les autres) en tâche de fond
        /// via le service hébergé (scope DI sécurisé).
        /// </summary>
        [HttpPost("sync-intelligent")]
        public async Task<IActionResult> LancerSyncIntelligente()
        {
            var lance = await backgroundScanner.LancerSynchronisationAsync();
            if (lance)
                return Ok("Synchronisation intelligente lancée en arrière-plan.");
            else
                return Conflict("Un scan est déjà en cours.");
        }

        /// <summary>
        /// Récupère la liste de tous les modèles avec leurs chemins d'images.
        /// </summary>
        /// <returns>La liste des modèles.</returns>
        [HttpGet("modeles")]
        public IActionResult GetAllModeles([FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository)
        {
            var modeles = repository.GetAllModeles();
            return Ok(modeles);
        }

        /// <summary>
        /// Récupère un résumé léger de tous les modèles (sans chemins d'images).
        /// Utilise une projection SQL pour un chargement rapide des listes déroulantes.
        /// </summary>
        [HttpGet("modelesResume")]
        public async Task<IActionResult> GetAllModelesResume(
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository)
        {
            var modeles = await repository.GetAllModelesResumeAsync();

            foreach (var m in modeles)
            {
                if (!string.IsNullOrEmpty(m.CheminDossier) && m.CheminDossier.StartsWith("/data/3D_Maquettes"))
                {
                    m.CheminDossier = m.CheminDossier
                                    .Replace("/data/3D_Maquettes", @"\\ds923.file4all.fr\Maquette\3D_Maquettes")
                                    .Replace('/', '\\');
                }
            }
            return Ok(modeles);
        }

        /// <summary>
        /// Récupère uniquement les chemins d'images d'un modèle spécifique.
        /// Endpoint léger pour le chargement à la demande de la galerie.
        /// </summary>
        [HttpGet("modele/{id}/images")]
        public async Task<IActionResult> GetImagesForModele(
            int id,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository)
        {
            var images = await repository.GetImagesForModeleAsync(id);
            return Ok(images);
        }

        /// <summary>
        /// Sert une image à partir de son chemin absolu sur le NAS.
        /// Le chemin est passé en paramètre de requête (URL-encodé).
        /// </summary>
        /// <param name="chemin">Chemin absolu (UNC ou local) vers le fichier image.</param>
        /// <param name="configuration">Configuration donnant les racines autorisées.</param>
        /// <returns>Le fichier image en streaming HTTP.</returns>
        [HttpGet("image")]
        public IActionResult GetImage(
            [FromQuery] string chemin,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            if (string.IsNullOrWhiteSpace(chemin))
                return BadRequest("Le paramètre 'chemin' est requis.");

            var extension = Path.GetExtension(chemin).ToLowerInvariant();
            if (extension is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp")
                || !CheminsSecurises.EstAutorise(configuration, chemin))
                return NotFound("Image introuvable.");
            chemin = Path.GetFullPath(chemin);

            if (!System.IO.File.Exists(chemin))
            {
                logger.LogWarning("Image introuvable : {Chemin}", chemin);
                return NotFound($"Image introuvable : {chemin}");
            }

            var contentType = extension switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".bmp" => "image/bmp",
                ".webp" => "image/webp",
                _ => "application/octet-stream"
            };

            var stream = System.IO.File.OpenRead(chemin);
            return File(stream, contentType);
        }

        /// <summary>
        /// Crée l'arborescence d'un nouveau modèle sur le NAS (Famille > Sujet > Modèle)
        /// et enregistre les entités correspondantes en base de données.
        /// </summary>
        [HttpPost("creerModele")]
        public IActionResult CreerModele(
            [FromBody] CreerModeleRequete requete,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            if (string.IsNullOrWhiteSpace(requete.NomFamille) ||
                string.IsNullOrWhiteSpace(requete.NomSujet) ||
                string.IsNullOrWhiteSpace(requete.NomModele))
                return BadRequest("Les 3 champs (Famille, Sujet, Modèle) sont requis.");

            if (!CheminsSecurises.EstNomSimple(requete.NomFamille) ||
                !CheminsSecurises.EstNomSimple(requete.NomSujet) ||
                !CheminsSecurises.EstNomSimple(requete.NomModele))
                return BadRequest("Les noms ne doivent contenir ni « / » ni « \\ », et ne peuvent pas être « . » ou « .. ».");

            if (new[] { requete.NomFamille, requete.NomSujet, requete.NomModele }.Any(FiltreElementsMasques.EstNomMasque))
                return BadRequest("Les noms commençant par « . » ou « @ » et les noms système sont réservés.");

            try
            {
                var roots = configuration.GetSection("ScannerSettings:RootDirectories").Get<string[]>();
                if (roots == null || roots.Length == 0)
                    return BadRequest("Aucun dossier racine configuré.");

                var cheminDossier = System.IO.Path.Combine(roots[0], requete.NomFamille, requete.NomSujet, requete.NomModele);

                if (!CheminsSecurises.EstAutorise(configuration, cheminDossier))
                    return BadRequest("Le dossier racine configuré est hors des emplacements autorisés.");
                cheminDossier = System.IO.Path.GetFullPath(cheminDossier);

                if (repository.GetModeleByChemin(cheminDossier) != null)
                    return Conflict("Ce modèle existe déjà en base de données.");

                System.IO.Directory.CreateDirectory(cheminDossier);
                logger.LogInformation("Dossier créé : {Chemin}", cheminDossier);

                // Famille : récupérer ou créer
                var famille = repository.GetFamilleByName(requete.NomFamille);
                if (famille == null)
                {
                    famille = new Famille { NomFamille = requete.NomFamille };
                    repository.SaveFamille(famille);
                }

                // Sujet : récupérer (dans cette famille) ou créer
                var sujet = repository.GetSujetByNameAndFamilleId(requete.NomSujet, famille.FamilleID);
                if (sujet == null)
                {
                    sujet = new Sujet { NomSujet = requete.NomSujet, FamilleID = famille.FamilleID };
                    repository.SaveSujet(sujet);
                }

                // Modèle : créer
                var modele = new Modele
                {
                    Description = requete.NomModele,
                    CheminDossier = cheminDossier,
                    SujetID = sujet.SujetID
                };
                repository.SaveModele(modele);

                // Hydrater les navigations pour la réponse JSON
                modele.Sujet = sujet;
                sujet.Famille = famille;

                logger.LogInformation("Modèle créé : {Description} (ID={Id})", modele.Description, modele.ModeleID);
                return Ok(modele);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors de la création du modèle.");
                return StatusCode(500, $"Erreur interne : {ex.Message}");
            }
        }

        /// <summary>
        /// Téléverse des fichiers dans le dossier d'un modèle existant.
        /// Les images (jpg, png, etc.) sont automatiquement ajoutées à la liste CheminsImages du modèle.
        /// </summary>
        [HttpPost("uploadFichiers/{modeleId}")]
        [DisableRequestSizeLimit]
        [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue, ValueCountLimit = int.MaxValue)]
        public async Task<IActionResult> UploadFichiers(
            int modeleId,
            [FromForm] List<IFormFile> fichiers,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var modele = repository.GetModeleById(modeleId);
            if (modele == null)
                return NotFound("Modèle introuvable.");

            if (string.IsNullOrWhiteSpace(modele.CheminDossier))
                return BadRequest("Le modèle n'a pas de chemin de dossier.");

            if (!CheminsSecurises.EstAutorise(configuration, modele.CheminDossier))
                return BadRequest("Le dossier du modèle est hors des racines autorisées.");

            if (fichiers == null || fichiers.Count == 0)
                return BadRequest("Aucun fichier envoyé.");

            try
            {
                var extensionsImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };

                var cibles = new List<(IFormFile Fichier, string Chemin)>();
                foreach (var fichier in fichiers)
                {
                    var nom = fichier.FileName.Replace('\\', '/').Split('/').Last();
                    var chemin = CheminsSecurises.Combiner(modele.CheminDossier, nom);
                    if (chemin == null)
                        return BadRequest($"Nom de fichier refusé : {fichier.FileName}");
                    cibles.Add((fichier, chemin));
                }

                foreach (var (fichier, cheminFichier) in cibles)
                {
                    using var stream = new FileStream(cheminFichier, FileMode.Create);
                    await fichier.CopyToAsync(stream);

                    var ext = System.IO.Path.GetExtension(fichier.FileName);
                    if (extensionsImages.Contains(ext)
                        && !FiltreElementsMasques.EstNomMasque(Path.GetFileName(cheminFichier))
                        && !modele.CheminsImages.Contains(cheminFichier))
                    {
                        modele.CheminsImages.Add(cheminFichier);
                    }

                    logger.LogInformation("Fichier enregistré : {Chemin}", cheminFichier);
                }

                repository.UpdateModele(modele);
                return Ok(new { Message = $"{fichiers.Count} fichier(s) enregistré(s).", ModeleId = modeleId });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors de l'upload des fichiers.");
                return StatusCode(500, $"Erreur interne : {ex.Message}");
            }
        }

        /// <summary>
        /// Téléverse un dossier complet (fichiers et sous-dossiers) dans le dossier d'un modèle existant.
        /// Chaque fichier est accompagné de son chemin relatif à la racine du dossier téléversé
        /// (champ de formulaire « cheminsRelatifs », envoyé dans le même ordre que les fichiers),
        /// ce qui permet de recréer l'arborescence complète côté serveur.
        /// </summary>
        /// <remarks>
        /// Le client envoie le dossier par lots pour éviter les requêtes trop volumineuses.
        /// Les limites de taille par défaut d'ASP.NET Core (30 Mo) sont désactivées ici.
        /// </remarks>
        [HttpPost("uploadDossier/{modeleId}")]
        [DisableRequestSizeLimit]
        [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue, ValueCountLimit = int.MaxValue)]
        public async Task<IActionResult> UploadDossier(
            int modeleId,
            [FromForm] List<IFormFile> fichiers,
            [FromForm] List<string> cheminsRelatifs,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var modele = repository.GetModeleById(modeleId);
            if (modele == null)
                return NotFound("Modèle introuvable.");

            if (string.IsNullOrWhiteSpace(modele.CheminDossier))
                return BadRequest("Le modèle n'a pas de chemin de dossier.");

            if (!CheminsSecurises.EstAutorise(configuration, modele.CheminDossier))
                return BadRequest("Le dossier du modèle est hors des racines autorisées.");

            if (fichiers == null || fichiers.Count == 0)
                return BadRequest("Aucun fichier envoyé.");

            try
            {
                var racine = Path.GetFullPath(modele.CheminDossier);

                var extensionsImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };

                var cibles = new List<(IFormFile Fichier, string Chemin)>();
                for (int i = 0; i < fichiers.Count; i++)
                {
                    var fichier = fichiers[i];

                    // Le chemin relatif accompagne le fichier ; à défaut on retombe sur son nom seul.
                    var relatif = (cheminsRelatifs != null && i < cheminsRelatifs.Count)
                        ? cheminsRelatifs[i]
                        : fichier.FileName;

                    var cheminFichier = CheminsSecurises.Combiner(racine, relatif);
                    if (cheminFichier == null)
                        return BadRequest($"Chemin relatif refusé : {relatif}");
                    cibles.Add((fichier, cheminFichier));
                }

                Directory.CreateDirectory(racine);

                foreach (var (fichier, cheminFichier) in cibles)
                {
                    var dossierCible = Path.GetDirectoryName(cheminFichier);
                    if (!string.IsNullOrEmpty(dossierCible))
                        Directory.CreateDirectory(dossierCible);

                    using (var stream = new FileStream(cheminFichier, FileMode.Create))
                        await fichier.CopyToAsync(stream);

                    if (extensionsImages.Contains(Path.GetExtension(cheminFichier))
                        && !FiltreElementsMasques.EstCheminRelatifMasque(Path.GetRelativePath(racine, cheminFichier))
                        && !modele.CheminsImages.Contains(cheminFichier))
                    {
                        modele.CheminsImages.Add(cheminFichier);
                    }
                }

                repository.UpdateModele(modele);
                logger.LogInformation(
                    "{Count} fichier(s) téléversés dans {Chemin}", fichiers.Count, modele.CheminDossier);

                return Ok(new { Message = $"{fichiers.Count} fichier(s) enregistré(s).", ModeleId = modeleId });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors du téléversement du dossier.");
                return StatusCode(500, $"Erreur interne : {ex.Message}");
            }
        }

        /// <summary>
        /// Réindexe les images d'un modèle en parcourant son dossier et ses sous-dossiers.
        /// À appeler après une copie de fichiers réalisée en dehors de l'API (copie réseau directe
        /// depuis le client Windows vers le partage du NAS).
        /// </summary>
        [HttpPost("reindexerModele/{id}")]
        public IActionResult ReindexerModele(
            int id,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var modele = repository.GetModeleById(id);
            if (modele == null)
                return NotFound("Modèle introuvable.");

            if (string.IsNullOrWhiteSpace(modele.CheminDossier)
                || !CheminsSecurises.EstAutorise(configuration, modele.CheminDossier)
                || !Directory.Exists(modele.CheminDossier))
                return NotFound("Dossier introuvable sur le disque.");

            try
            {
                var images = FiltreElementsMasques
                    .EnumererFichiersVisibles(modele.CheminDossier)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant()
                        is ".jpg" or ".jpeg" or ".png" or ".webp")
                    .ToList();

                modele.CheminsImages = images;
                repository.UpdateModele(modele);

                logger.LogInformation("Modèle {Id} réindexé : {Count} image(s).", id, images.Count);
                return Ok(new { ModeleId = id, Images = images.Count });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors de la réindexation du modèle {Id}.", id);
                return StatusCode(500, $"Erreur interne : {ex.Message}");
            }
        }

        /// <summary>
        /// Vérifie si un scan est en cours.
        /// </summary>
        [HttpGet("scan-status")]
        public IActionResult GetScanStatus()
        {
            return Ok(new { scanEnCours = backgroundScanner.ScanEnCours });
        }

        /// <summary>
        /// Vide le cache des modèles (endpoint de maintenance).
        /// </summary>
        [HttpPost("invalidate-cache")]
        public IActionResult InvalidateCache()
        {
            backgroundScanner.InvaliderCache();
            return Ok("Cache invalidé.");
        }

        /// <summary>
        /// Récupère le pourcentage d'avancement et la phase du scan en cours.
        /// </summary>
        [HttpGet("scan-progress")]
        public IActionResult GetScanProgress()
        {
            return Ok(new
            {
                progression = backgroundScanner.ProgressionScan,
                phase = backgroundScanner.PhaseOperation,
                elapsedSeconds = (int)backgroundScanner.ElapsedSeconds
            });
        }

        /// <summary>
        /// Récupère les entrées du journal de scan depuis un index donné.
        /// Permet au client de ne récupérer que les nouvelles entrées (pagination incrémentale).
        /// </summary>
        [HttpGet("scan-log")]
        public IActionResult GetScanLog([FromQuery] int fromIndex = 0)
        {
            var entries = FolderScannerService.GetScanLogDepuis(fromIndex);
            return Ok(new
            {
                entries,
                totalCount = FolderScannerService.ScanLogCount
            });
        }

        #endregion

        #region Contenu et Fichiers 3D

        /// <summary>
        /// Liste les fichiers, dossiers et fichiers 3D à la racine du dossier d'un modèle.
        /// Les fichiers 3D sont aussi détectés à l'intérieur des archives ZIP, RAR et 7z.
        /// </summary>
        [HttpGet("modele/{id}/contenu")]
        public IActionResult GetContenuModele(
            int id,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var modele = repository.GetModeleById(id);
            if (modele == null) return NotFound();
            if (string.IsNullOrWhiteSpace(modele.CheminDossier)
                || !CheminsSecurises.EstAutorise(configuration, modele.CheminDossier)
                || !Directory.Exists(modele.CheminDossier))
                return NotFound("Dossier introuvable sur le disque.");

            var extensions3D = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".stl", ".obj", ".step", ".stp", ".3mf" };

            var contenu = new ContenuModele();

            var dossierModele = new DirectoryInfo(modele.CheminDossier);

            foreach (var dir in dossierModele.GetDirectories().Where(FiltreElementsMasques.EstVisible))
                contenu.Dossiers.Add(dir.Name);

            var fichiersVisibles = dossierModele.GetFiles().Where(FiltreElementsMasques.EstVisible).ToList();

            foreach (var file in fichiersVisibles)
            {
                contenu.Fichiers.Add(file.Name);

                if (extensions3D.Contains(file.Extension))
                    contenu.Fichiers3D.Add(new Fichier3D { Nom = file.Name });
            }

            // Détecter les fichiers 3D à l'intérieur des archives (ZIP, RAR, 7z)
            var extensionsArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".zip", ".rar", ".7z" };

            foreach (var file in fichiersVisibles)
            {
                if (!extensionsArchives.Contains(file.Extension))
                    continue;

                try
                {
                    using var archive = ArchiveFactory.OpenArchive(file.FullName);
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.IsDirectory) continue;
                        var entryName = entry.Key;
                        if (!string.IsNullOrEmpty(entryName)
                            && extensions3D.Contains(Path.GetExtension(entryName))
                            && !FiltreElementsMasques.EstCheminRelatifMasque(entryName))
                        {
                            contenu.Fichiers3D.Add(new Fichier3D
                            {
                                Nom = entryName,
                                NomArchive = file.Name
                            });
                        }
                    }
                }
                catch { /* Archive illisible, on l'ignore */ }
            }

            return Ok(contenu);
        }

        /// <summary>
        /// Sert un fichier 3D depuis le dossier du modèle (direct ou extrait d'une archive ZIP, RAR ou 7z).
        /// </summary>
        [HttpGet("modele/{id}/fichier3d")]
        public async Task<IActionResult> GetFichier3D(
            int id,
            [FromQuery] string nom,
            [FromQuery] string? archive,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var modele = repository.GetModeleById(id);
            if (modele == null) return NotFound();
            if (string.IsNullOrWhiteSpace(modele.CheminDossier))
                return BadRequest("Le modèle n'a pas de chemin de dossier.");
            if (!CheminsSecurises.EstAutorise(configuration, modele.CheminDossier))
                return NotFound("Dossier introuvable sur le disque.");

            if (string.IsNullOrWhiteSpace(archive))
            {
                var chemin = CheminsSecurises.Combiner(modele.CheminDossier, nom);
                if (chemin == null)
                    return BadRequest("Nom de fichier refusé.");
                if (!System.IO.File.Exists(chemin))
                    return NotFound("Fichier 3D introuvable.");
                return PhysicalFile(chemin, "application/octet-stream", Path.GetFileName(chemin), enableRangeProcessing: true);
            }

            if (!CheminsSecurises.EstNomSimple(archive))
                return BadRequest("Nom d'archive refusé.");

            var cheminArchive = CheminsSecurises.Combiner(modele.CheminDossier, archive);
            if (cheminArchive == null)
                return BadRequest("Nom d'archive refusé.");
            if (!System.IO.File.Exists(cheminArchive))
                return NotFound("Archive introuvable.");

            var extArchive = Path.GetExtension(archive).ToLowerInvariant();

            // Archives ZIP : System.IO.Compression, plus performant
            if (extArchive == ".zip")
            {
                var zip = ZipFile.OpenRead(cheminArchive);
                HttpContext.Response.RegisterForDispose(zip);

                var zipEntry = zip.GetEntry(nom);
                if (zipEntry == null)
                    return NotFound("Fichier introuvable dans l'archive ZIP.");

                return await DiffuserEntreeArchiveAsync(zipEntry.Open(), zipEntry.Length, nom);
            }

            // Archives RAR et 7z : SharpCompress
            var arc = ArchiveFactory.OpenArchive(cheminArchive);
            HttpContext.Response.RegisterForDispose(arc);

            var found = arc.Entries.FirstOrDefault(e =>
                !e.IsDirectory && string.Equals(e.Key, nom, StringComparison.OrdinalIgnoreCase));
            if (found == null)
                return NotFound("Fichier introuvable dans l'archive.");

            return await DiffuserEntreeArchiveAsync(found.OpenEntryStream(), found.Size, nom);
        }

        /// <summary>
        /// Indique l'état de l'aperçu compact d'un STL, OBJ ou 3MF et lance sa préparation s'il manque.
        /// </summary>
        /// <returns>
        /// Un objet <c>{ etat }</c> valant « pret », « preparation », « attente » ou « indisponible ».
        /// Quand l'état vaut « pret », il porte aussi <c>allege</c>, <c>triangles</c>,
        /// <c>trianglesAllege</c> et <c>octetsHd</c>.
        /// </returns>
        [HttpGet("modele/{id}/apercu3d/etat")]
        public IActionResult GetEtatApercu3D(
            int id,
            [FromQuery] string nom,
            [FromQuery] string? archive,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
            [FromServices] PreparationModelesService preparation)
        {
            var erreur = ResoudreSourceApercu(id, nom, archive, repository, configuration,
                out var source, out var entree);
            if (erreur != null) return erreur;

            var etat = EstPreparable(nom)
                ? preparation.Demander(source, entree)
                : PreparationModelesService.EtatIndisponible;
            if (etat == PreparationModelesService.EtatPret && preparation.Decrire(source, entree) is { } description)
            {
                return Ok(new
                {
                    etat,
                    allege = description.Allege,
                    triangles = description.Triangles,
                    trianglesAllege = description.TrianglesAllege,
                    octetsHd = description.OctetsHd
                });
            }
            return Ok(new { etat });
        }

        /// <summary>
        /// Sert l'aperçu compact (GLB) déjà préparé d'un STL, OBJ ou 3MF.
        /// </summary>
        /// <param name="id">Identifiant du modèle.</param>
        /// <param name="nom">Nom du fichier, ou de l'entrée si une archive est indiquée.</param>
        /// <param name="archive">Nom de l'archive, ou <c>null</c>.</param>
        /// <param name="niveau">« allege » pour la version allégée ; sinon la version complète.</param>
        /// <param name="repository">Accès aux modèles.</param>
        /// <param name="configuration">Configuration des bases autorisées.</param>
        /// <param name="preparation">Service de préparation des aperçus.</param>
        [HttpGet("modele/{id}/apercu3d")]
        public IActionResult GetApercu3D(
            int id,
            [FromQuery] string nom,
            [FromQuery] string? archive,
            [FromQuery] string? niveau,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
            [FromServices] PreparationModelesService preparation)
        {
            var erreur = ResoudreSourceApercu(id, nom, archive, repository, configuration,
                out var source, out var entree);
            if (erreur != null) return erreur;

            var chemin = EstPreparable(nom)
                ? preparation.TrouverApercu(source, entree, niveau == "allege")
                : null;
            if (chemin == null) return NotFound("Aperçu non disponible.");
            var etiquette = Path.GetFileName(chemin);
            Response.Headers.CacheControl = "no-cache";
            return PhysicalFile(chemin, "model/gltf-binary", DateTimeOffset.UnixEpoch,
                new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{etiquette}\""), enableRangeProcessing: true);
        }

        /// <summary>Indique si le fichier demandé peut être préparé (STL, OBJ ou 3MF).</summary>
        private static bool EstPreparable(string nom) => ConvertisseurModele.TailleMinimale(nom) != null;

        /// <summary>
        /// Résout et contrôle la source d'un aperçu : le modèle lui-même, ou l'archive qui le contient.
        /// </summary>
        /// <param name="id">Identifiant du modèle.</param>
        /// <param name="nom">Nom du fichier, ou de l'entrée si une archive est indiquée.</param>
        /// <param name="archive">Nom de l'archive, ou <c>null</c>.</param>
        /// <param name="repository">Accès aux modèles.</param>
        /// <param name="configuration">Configuration des bases autorisées.</param>
        /// <param name="source">Chemin contrôlé du modèle ou de l'archive.</param>
        /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
        /// <returns>La réponse d'erreur, ou <c>null</c> si la source est acceptée.</returns>
        private IActionResult? ResoudreSourceApercu(
            int id,
            string nom,
            string? archive,
            StlExplorerServer.Repositories.IMetadonneesRepository repository,
            Microsoft.Extensions.Configuration.IConfiguration configuration,
            out string source,
            out string? entree)
        {
            source = string.Empty;
            entree = null;

            var modele = repository.GetModeleById(id);
            if (modele == null) return NotFound();
            if (string.IsNullOrWhiteSpace(modele.CheminDossier))
                return BadRequest("Le modèle n'a pas de chemin de dossier.");
            if (!CheminsSecurises.EstAutorise(configuration, modele.CheminDossier))
                return NotFound("Dossier introuvable sur le disque.");

            if (string.IsNullOrWhiteSpace(archive))
            {
                var chemin = CheminsSecurises.Combiner(modele.CheminDossier, nom);
                if (chemin == null)
                    return BadRequest("Nom de fichier refusé.");
                if (!System.IO.File.Exists(chemin))
                    return NotFound("Fichier 3D introuvable.");
                source = chemin;
                return null;
            }

            if (!CheminsSecurises.EstNomSimple(archive))
                return BadRequest("Nom d'archive refusé.");

            var cheminArchive = CheminsSecurises.Combiner(modele.CheminDossier, archive);
            if (cheminArchive == null)
                return BadRequest("Nom d'archive refusé.");
            if (!System.IO.File.Exists(cheminArchive))
                return NotFound("Archive introuvable.");

            source = cheminArchive;
            entree = nom;
            return null;
        }

        /// <summary>
        /// Envoie une entrée d'archive directement au client, sans la stocker en mémoire.
        /// </summary>
        /// <param name="contenu">Flux de décompression de l'entrée.</param>
        /// <param name="taille">Taille décompressée attendue (0 si inconnue).</param>
        /// <param name="nom">Nom du fichier, pour l'en-tête Content-Disposition.</param>
        /// <remarks>
        /// L'entrée est envoyée au fil de la décompression, sans passer par un tampon en
        /// mémoire. Mesures sur un fichier de 92 Mo dans une archive 7z (NAS DS923+) :
        ///
        ///   diffusion au fil de l'eau : premier octet 0,05 s — total 11,5 s
        ///   chargement complet        : premier octet 11,4 s — total 11,7 s
        ///
        /// Le temps total est identique : il est dicté par le débit de décompression du
        /// NAS (~8 Mo/s sur ce fichier), pas par la méthode d'envoi. La diffusion gagne
        /// donc sur les deux seuls axes qui restent — la mémoire ne dépend plus de la
        /// taille du fichier, et l'utilisateur voit une progression dès la première
        /// seconde au lieu d'un écran figé pendant onze secondes.
        ///
        /// Le Content-Length reste annoncé à partir de la taille déclarée par l'archive,
        /// ce qui permet au visualiseur d'afficher un pourcentage.
        /// </remarks>
        private async Task<IActionResult> DiffuserEntreeArchiveAsync(Stream contenu, long taille, string nom)
        {
            using (contenu)
            {
                Response.ContentType = "application/octet-stream";
                if (taille > 0)
                    Response.ContentLength = taille;

                Response.Headers.ContentDisposition =
                    $"inline; filename=\"{Uri.EscapeDataString(Path.GetFileName(nom))}\"";

                await contenu.CopyToAsync(Response.Body, 1024 * 1024, HttpContext.RequestAborted);
            }

            return new EmptyResult();
        }

        /// <summary>
        /// Renomme le dossier physique d'un modèle sur le NAS et met à jour la base de données.
        /// </summary>
        [HttpPut("renommerModele/{id}")]
        public IActionResult RenommerModele(
            int id,
            [FromBody] RenommerModeleRequete requete,
            [FromServices] StlExplorerServer.Repositories.IMetadonneesRepository repository,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            if (string.IsNullOrWhiteSpace(requete.NouveauNom))
                return BadRequest("Le nouveau nom est requis.");

            if (!CheminsSecurises.EstNomSimple(requete.NouveauNom))
                return BadRequest("Le nom ne doit contenir ni « / » ni « \\ », et ne peut pas être « . » ou « .. ».");

            if (FiltreElementsMasques.EstNomMasque(requete.NouveauNom))
                return BadRequest("Les noms commençant par « . » ou « @ » et les noms système sont réservés.");

            var modele = repository.GetModeleById(id);
            if (modele == null) return NotFound();
            if (string.IsNullOrWhiteSpace(modele.CheminDossier))
                return BadRequest("Le modèle n'a pas de chemin de dossier.");

            if (!CheminsSecurises.EstAutorise(configuration, modele.CheminDossier))
                return BadRequest("Le dossier du modèle est hors des racines autorisées.");

            var dossierParent = Path.GetDirectoryName(modele.CheminDossier);
            if (dossierParent == null) return BadRequest("Chemin parent introuvable.");

            var nouveauChemin = CheminsSecurises.Combiner(dossierParent, requete.NouveauNom);
            if (nouveauChemin == null)
                return BadRequest("Nouveau nom refusé.");
            if (Directory.Exists(nouveauChemin))
                return Conflict("Un dossier avec ce nom existe déjà.");

            try
            {
                Directory.Move(modele.CheminDossier, nouveauChemin);

                var ancienChemin = modele.CheminDossier;
                modele.CheminsImages = modele.CheminsImages
                    .Select(img => img.Replace(ancienChemin, nouveauChemin))
                    .ToList();

                modele.CheminDossier = nouveauChemin;
                modele.Description = requete.NouveauNom;
                repository.UpdateModele(modele);

                logger.LogInformation("Modèle renommé : {Ancien} → {Nouveau}", ancienChemin, nouveauChemin);
                return Ok(modele);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors du renommage du modèle.");
                return StatusCode(500, $"Erreur lors du renommage : {ex.Message}");
            }
        }

        #endregion

        #region Configuration

        /// <summary>
        /// Récupère la liste des dossiers racines configurés dans appsettings.json.
        /// </summary>
        [HttpGet("configuration/rootDirectories")]
        public IActionResult GetRootDirectories(
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            var roots = configuration.GetSection("ScannerSettings:RootDirectories").Get<string[]>() ?? new string[0];
            return Ok(roots);
        }

        /// <summary>
        /// Met à jour la liste des dossiers racines dans le fichier de configuration modifiable (override.json).
        /// Compatible Docker : n'écrit jamais dans appsettings.json (lecture seule dans le container).
        /// </summary>
        [HttpPut("configuration/rootDirectories")]
        public IActionResult SetRootDirectories(
            [FromBody] string[] directories,
            [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            if (directories.Any(string.IsNullOrWhiteSpace))
                return BadRequest("Un dossier racine est vide.");

            var refuses = directories
                .Where(d => !CheminsSecurises.EstRacineAutorisee(configuration, d))
                .ToList();
            if (refuses.Count > 0)
                return BadRequest(
                    $"Dossiers racines refusés : {string.Join(", ", refuses)}. "
                    + "Chaque dossier doit être un sous-dossier de : "
                    + $"{string.Join(", ", CheminsSecurises.BasesAutorisees(configuration))}.");

            try
            {
                var overrideDir = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "config");
                System.IO.Directory.CreateDirectory(overrideDir);
                var overridePath = System.IO.Path.Combine(overrideDir, "override.json");

                var json = System.IO.File.Exists(overridePath) ? System.IO.File.ReadAllText(overridePath) : "{}";
                var jsonNode = System.Text.Json.Nodes.JsonNode.Parse(json)
                    ?? new System.Text.Json.Nodes.JsonObject();

                if (jsonNode["ScannerSettings"] == null)
                    jsonNode["ScannerSettings"] = new System.Text.Json.Nodes.JsonObject();

                var arrayNode = new System.Text.Json.Nodes.JsonArray();
                foreach (var dir in directories)
                    arrayNode.Add(Path.GetFullPath(dir));

                jsonNode["ScannerSettings"]!["RootDirectories"] = arrayNode;

                var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                System.IO.File.WriteAllText(overridePath, jsonNode.ToJsonString(options));

                // Recharger IConfiguration pour que BackgroundScannerHostedService et les autres
                // services voient immédiatement les nouveaux chemins sans redémarrage.
                if (configuration is Microsoft.Extensions.Configuration.IConfigurationRoot configRoot)
                    configRoot.Reload();

                logger.LogInformation(
                    "Configuration des dossiers racines mise à jour : {Count} dossier(s)", directories.Length);
                return Ok("Configuration mise à jour.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur lors de la mise à jour de la configuration.");
                return StatusCode(500, $"Erreur : {ex.Message}");
            }
        }

        #endregion
    }
}