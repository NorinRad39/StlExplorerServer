using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Contenu d'un aperçu disponible dans le cache.</summary>
/// <param name="Allege">Indique si une version allégée existe.</param>
/// <param name="Triangles">Nombre de triangles de la version complète.</param>
/// <param name="TrianglesAllege">Nombre de triangles de la version allégée, ou 0.</param>
/// <param name="OctetsHd">Taille du GLB complet en octets.</param>
public sealed record DescriptionApercu(bool Allege, int Triangles, int TrianglesAllege, long OctetsHd);

/// <summary>
/// Prépare à la demande les aperçus compacts des modèles, une conversion à la fois,
/// et les conserve dans un cache plafonné.
/// </summary>
public sealed class PreparationModelesService : BackgroundService
{
    /// <summary>État d'un aperçu disponible dans le cache.</summary>
    public const string EtatPret = "pret";

    /// <summary>État d'un aperçu en attente ou en cours de conversion.</summary>
    public const string EtatPreparation = "preparation";

    /// <summary>État d'un aperçu mis en file derrière une autre conversion.</summary>
    public const string EtatAttente = "attente";

    /// <summary>État d'un aperçu qui ne sera pas produit.</summary>
    public const string EtatIndisponible = "indisponible";

    /// <summary>Version du convertisseur, à augmenter quand le format produit change.</summary>
    private const string VersionConvertisseur = "3";

    /// <summary>Nombre maximal de conversions en file.</summary>
    private const int CapaciteFile = 20;

    /// <summary>Longueur d'une clé de cache en caractères hexadécimaux.</summary>
    private const int LongueurCle = 64;

    /// <summary>Suffixe d'un aperçu complet.</summary>
    private const string SuffixeApercu = ".v" + VersionConvertisseur + ".complet.glb";

    /// <summary>Suffixe d'un aperçu allégé.</summary>
    private const string SuffixeApercuAllege = ".v" + VersionConvertisseur + ".allege.glb";

    /// <summary>Suffixe des aperçus de la première version, supprimés au démarrage.</summary>
    private const string SuffixeAncienApercu = ".complet.glb";

    /// <summary>Suffixe des aperçus complets de la deuxième version, supprimés au démarrage.</summary>
    private const string SuffixeApercuDeuxiemeVersion = ".v2.complet.glb";

    /// <summary>Suffixe des aperçus allégés de la deuxième version, supprimés au démarrage.</summary>
    private const string SuffixeApercuAllegeDeuxiemeVersion = ".v2.allege.glb";

    /// <summary>Suffixe d'un aperçu en cours d'écriture.</summary>
    private const string SuffixeTemporaire = ".tmp";

    /// <summary>Suffixe d'un aperçu allégé en cours d'écriture.</summary>
    private const string SuffixeTemporaireAllege = SuffixeTemporaire + ConvertisseurModele.SuffixeAllege;

    /// <summary>Suffixe d'un aperçu complet écrit seulement en partie.</summary>
    private const string SuffixePartiel = SuffixeTemporaire + ConvertisseurModele.SuffixePartiel;

    /// <summary>Suffixe d'un aperçu allégé écrit seulement en partie.</summary>
    private const string SuffixePartielAllege = SuffixeTemporaireAllege + ConvertisseurModele.SuffixePartiel;

    /// <summary>Suffixe d'une entrée d'archive extraite.</summary>
    private const string SuffixeExtraction = ".tmp.src";

    /// <summary>Durée maximale d'une conversion.</summary>
    private static readonly TimeSpan DelaiMaximal = TimeSpan.FromMinutes(10);

    /// <summary>Conversions en attente.</summary>
    private readonly Channel<Demande> _file = Channel.CreateBounded<Demande>(CapaciteFile);

    /// <summary>Clés en attente ou en cours, pour ne pas les mettre deux fois en file.</summary>
    private readonly ConcurrentDictionary<string, byte> _enAttente = new();

    /// <summary>Clé de la conversion en cours.</summary>
    private volatile string? _enCours;

    /// <summary>Clés dont la conversion n'a rien produit depuis le démarrage.</summary>
    private readonly ConcurrentDictionary<string, byte> _echecs = new();

    /// <summary>Journal du service.</summary>
    private readonly ILogger<PreparationModelesService> _logger;

    /// <summary>Chemin absolu du dossier de cache.</summary>
    private readonly string _dossier = string.Empty;

    /// <summary>Taille maximale cumulée des aperçus conservés.</summary>
    private readonly long _plafond;

    /// <summary>Indique si le dossier de cache est utilisable.</summary>
    private readonly bool _actif;

    /// <summary>Lit la configuration et vérifie que le dossier de cache est utilisable.</summary>
    public PreparationModelesService(IConfiguration configuration, ILogger<PreparationModelesService> logger)
    {
        _logger = logger;
        _plafond = configuration.GetValue<long?>("CachePrepare:PlafondOctets") ?? 5_368_709_120;

        try
        {
            _dossier = Path.GetFullPath(configuration["CachePrepare:Dossier"] ?? "/app/cache");
            if (CheminsSecurises.EstAutorise(configuration, _dossier))
            {
                _logger.LogWarning("Préparation désactivée : le cache {Dossier} est dans une base de modèles.", _dossier);
                return;
            }
            if (CheminsSecurises.BasesAutorisees(configuration)
                .Any(b => CheminsSecurises.EstSous(_dossier, Path.GetFullPath(b))))
            {
                _logger.LogWarning("Préparation désactivée : le cache {Dossier} contient une base de modèles.", _dossier);
                return;
            }

            Directory.CreateDirectory(_dossier);
            var essai = Path.Combine(_dossier, Guid.NewGuid().ToString("N") + SuffixeTemporaire);
            File.WriteAllBytes(essai, []);
            File.Delete(essai);
            _actif = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Préparation désactivée : dossier de cache {Dossier} inutilisable.", _dossier);
        }
    }

    /// <summary>Indique l'état d'un aperçu et met sa conversion en file s'il manque.</summary>
    /// <param name="source">Chemin contrôlé du modèle ou de l'archive.</param>
    /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    /// <returns>
    /// <see cref="EtatPret"/>, <see cref="EtatPreparation"/>, <see cref="EtatAttente"/>
    /// ou <see cref="EtatIndisponible"/>.
    /// </returns>
    public string Demander(string source, string? entree)
    {
        if (!_actif) return EtatIndisponible;
        if (entree == null && new FileInfo(source).Length < ConvertisseurModele.TailleMinimale(source))
            return EtatIndisponible;
        if (TrouverApercu(source, entree) != null) return EtatPret;

        var cle = CalculerCle(source, entree);
        if (_echecs.ContainsKey(cle)) return EtatIndisponible;
        if (_enAttente.TryAdd(cle, 0) && !_file.Writer.TryWrite(new Demande(cle, source, entree)))
        {
            _enAttente.TryRemove(cle, out _);
            return EtatIndisponible;
        }
        return _enCours != cle && _enAttente.Count > 1 ? EtatAttente : EtatPreparation;
    }

    /// <summary>Renvoie le fichier d'un aperçu déjà préparé et rafraîchit sa date d'usage.</summary>
    /// <param name="source">Chemin contrôlé du modèle ou de l'archive.</param>
    /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    /// <param name="allege"><c>true</c> pour la version allégée, <c>false</c> pour la version complète.</param>
    /// <returns>Le chemin du GLB, ou <c>null</c> si le niveau demandé n'existe pas.</returns>
    public string? TrouverApercu(string source, string? entree, bool allege = false)
    {
        if (!_actif) return null;
        var cle = CalculerCle(source, entree);
        var complet = CheminApercu(cle);
        if (!File.Exists(complet)) return null;

        var reduit = CheminApercuAllege(cle);
        var reduitPresent = File.Exists(reduit);
        Rafraichir(complet);
        if (reduitPresent) Rafraichir(reduit);

        if (!allege) return complet;
        return reduitPresent ? reduit : null;
    }

    /// <summary>Décrit un aperçu déjà préparé, et supprime un aperçu illisible.</summary>
    /// <param name="source">Chemin contrôlé du modèle ou de l'archive.</param>
    /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    /// <returns>La description, ou <c>null</c> si l'aperçu manque ou est illisible.</returns>
    public DescriptionApercu? Decrire(string source, string? entree)
    {
        var complet = TrouverApercu(source, entree);
        if (complet == null) return null;
        var reduit = TrouverApercu(source, entree, allege: true);

        try
        {
            return new DescriptionApercu(
                reduit != null,
                EcritureGlb.LireNombreTriangles(complet),
                reduit == null ? 0 : EcritureGlb.LireNombreTriangles(reduit),
                new FileInfo(complet).Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Aperçu {Chemin} illisible, supprimé.", complet);
            var cle = CalculerCle(source, entree);
            Supprimer(CheminApercu(cle));
            Supprimer(CheminApercuAllege(cle));
            return null;
        }
    }

    /// <summary>Met à jour la date d'usage d'un fichier du cache.</summary>
    private void Rafraichir(string chemin)
    {
        try
        {
            File.SetLastWriteTimeUtc(chemin, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Date de l'aperçu {Chemin} non mise à jour.", chemin);
        }
    }

    /// <summary>Nettoie les restes d'un arrêt, puis traite les demandes une par une.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_actif) return;
        SupprimerRestes();

        await foreach (var demande in _file.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                _enCours = demande.Cle;
                await ConvertirAsync(demande, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _echecs.TryAdd(demande.Cle, 0);
                _logger.LogError(ex, "Préparation en échec pour {Source}.", demande.Source);
            }
            finally
            {
                _enAttente.TryRemove(demande.Cle, out _);
                _enCours = null;
            }
        }
    }

    /// <summary>Lance le convertisseur en priorité basse et publie son résultat.</summary>
    private async Task ConvertirAsync(Demande demande, CancellationToken arret)
    {
        var temporaire = Path.Combine(_dossier, demande.Cle + SuffixeTemporaire);
        var destination = CheminApercu(demande.Cle);
        var demarrage = new ProcessStartInfo("nice")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] arguments =
        [
            "-n", "10",
            Environment.ProcessPath!,
            Path.Combine(AppContext.BaseDirectory, "StlExplorerServer.dll"),
            "--preparer", demande.Source, temporaire
        ];
        foreach (var argument in arguments)
            demarrage.ArgumentList.Add(argument);
        if (demande.Entree != null)
            demarrage.ArgumentList.Add(demande.Entree);
        demarrage.Environment["DOTNET_GCHeapHardLimit"] = "0x80000000";
        demarrage.Environment["DOTNET_gcServer"] = "0";

        try
        {
            using var processus = Process.Start(demarrage)
                ?? throw new InvalidOperationException("Le convertisseur n'a pas démarré.");
            var sortie = processus.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var erreurs = processus.StandardError.ReadToEndAsync(CancellationToken.None);

            using var delai = CancellationTokenSource.CreateLinkedTokenSource(arret);
            delai.CancelAfter(DelaiMaximal);
            try
            {
                await processus.WaitForExitAsync(delai.Token);
            }
            catch (OperationCanceledException)
            {
                processus.Kill(entireProcessTree: true);
                await processus.WaitForExitAsync(CancellationToken.None);
                arret.ThrowIfCancellationRequested();
            }

            var code = processus.ExitCode;
            var messages = (await erreurs).Trim();
            if (!File.Exists(temporaire))
            {
                _echecs.TryAdd(demande.Cle, 0);
                _logger.LogWarning("Aperçu non produit pour {Source} (code {Code}) : {Erreurs}",
                    demande.Source, code, messages);
                return;
            }
            if (code != ConvertisseurModele.CodeReussi || messages.Length > 0)
            {
                _logger.LogWarning("Convertisseur pour {Source} (code {Code}) : {Erreurs}",
                    demande.Source, code, messages);
            }

            var allege = temporaire + ConvertisseurModele.SuffixeAllege;
            if (File.Exists(allege))
                File.Move(allege, CheminApercuAllege(demande.Cle), overwrite: true);
            File.Move(temporaire, destination, overwrite: true);
            _logger.LogInformation("Aperçu produit pour {Source} : {Mesures}", demande.Source, (await sortie).Trim());
            Purger();
            if (!File.Exists(destination))
                _echecs.TryAdd(demande.Cle, 0);
        }
        finally
        {
            Supprimer(temporaire);
            Supprimer(temporaire + ConvertisseurModele.SuffixeAllege);
            Supprimer(Path.Combine(_dossier, demande.Cle + SuffixePartiel));
            Supprimer(Path.Combine(_dossier, demande.Cle + SuffixePartielAllege));
            Supprimer(Path.Combine(_dossier, demande.Cle + SuffixeExtraction));
        }
    }

    /// <summary>Supprime les aperçus les moins récemment utilisés au-delà du plafond.</summary>
    private void Purger()
    {
        long total = 0;
        var paires = new DirectoryInfo(_dossier).GetFiles()
            .Where(f => EstFichierDuService(f.Name, SuffixeApercu)
                || EstFichierDuService(f.Name, SuffixeApercuAllege))
            .GroupBy(f => f.Name[..LongueurCle])
            .OrderByDescending(g => g.Max(f => f.LastWriteTimeUtc));
        foreach (var paire in paires)
        {
            total += paire.Sum(f => f.Length);
            if (total <= _plafond) continue;
            foreach (var fichier in paire) Supprimer(fichier.FullName);
        }
    }

    /// <summary>Supprime les fichiers temporaires et les aperçus d'ancien format.</summary>
    private void SupprimerRestes()
    {
        try
        {
            foreach (var fichier in Directory.GetFiles(_dossier))
            {
                var nom = Path.GetFileName(fichier);
                if (EstFichierDuService(nom, SuffixeTemporaire) || EstFichierDuService(nom, SuffixeExtraction)
                    || EstFichierDuService(nom, SuffixeTemporaireAllege) || EstFichierDuService(nom, SuffixeAncienApercu)
                    || EstFichierDuService(nom, SuffixePartiel) || EstFichierDuService(nom, SuffixePartielAllege)
                    || EstFichierDuService(nom, SuffixeApercuDeuxiemeVersion)
                    || EstFichierDuService(nom, SuffixeApercuAllegeDeuxiemeVersion))
                    Supprimer(fichier);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nettoyage du cache {Dossier} impossible.", _dossier);
        }
    }

    /// <summary>Indique si un nom est une clé de cache suivie du suffixe donné.</summary>
    private static bool EstFichierDuService(string nom, string suffixe) =>
        nom.Length == LongueurCle + suffixe.Length
        && nom.EndsWith(suffixe, StringComparison.Ordinal)
        && nom.Take(LongueurCle).All(char.IsAsciiHexDigitLower);

    /// <summary>Supprime un fichier du cache sans propager d'erreur.</summary>
    private void Supprimer(string chemin)
    {
        try
        {
            File.Delete(chemin);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Suppression de {Chemin} impossible.", chemin);
        }
    }

    /// <summary>Chemin de l'aperçu complet associé à une clé.</summary>
    private string CheminApercu(string cle) => Path.Combine(_dossier, cle + SuffixeApercu);

    /// <summary>Chemin de l'aperçu allégé associé à une clé.</summary>
    private string CheminApercuAllege(string cle) => Path.Combine(_dossier, cle + SuffixeApercuAllege);

    /// <summary>Clé de cache, qui change avec la source, sa taille, sa date ou le convertisseur.</summary>
    private static string CalculerCle(string source, string? entree)
    {
        var informations = new FileInfo(source);
        var texte = $"{VersionConvertisseur}|{source}|{informations.Length}|{informations.LastWriteTimeUtc.Ticks}|{entree}|complet";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(texte)));
    }

    /// <summary>Conversion à effectuer.</summary>
    /// <param name="Cle">Clé de cache.</param>
    /// <param name="Source">Chemin du modèle ou de l'archive.</param>
    /// <param name="Entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    private sealed record Demande(string Cle, string Source, string? Entree);
}
