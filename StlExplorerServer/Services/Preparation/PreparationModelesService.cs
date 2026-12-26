using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace StlExplorerServer.Services.Preparation;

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
    private const string VersionConvertisseur = "1";

    /// <summary>Nombre maximal de conversions en file.</summary>
    private const int CapaciteFile = 20;

    /// <summary>Longueur d'une clé de cache en caractères hexadécimaux.</summary>
    private const int LongueurCle = 64;

    /// <summary>Suffixe d'un aperçu complet.</summary>
    private const string SuffixeApercu = ".complet.glb";

    /// <summary>Suffixe d'un aperçu en cours d'écriture.</summary>
    private const string SuffixeTemporaire = ".tmp";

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
    /// <param name="source">Chemin contrôlé du STL ou de l'archive.</param>
    /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    /// <returns>
    /// <see cref="EtatPret"/>, <see cref="EtatPreparation"/>, <see cref="EtatAttente"/>
    /// ou <see cref="EtatIndisponible"/>.
    /// </returns>
    public string Demander(string source, string? entree)
    {
        if (!_actif) return EtatIndisponible;
        if (entree == null && new FileInfo(source).Length < ConvertisseurModele.TailleMinimale)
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
    /// <param name="source">Chemin contrôlé du STL ou de l'archive.</param>
    /// <param name="entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    /// <returns>Le chemin du GLB, ou <c>null</c> s'il n'existe pas.</returns>
    public string? TrouverApercu(string source, string? entree)
    {
        if (!_actif) return null;
        var chemin = CheminApercu(CalculerCle(source, entree));
        if (!File.Exists(chemin)) return null;

        try
        {
            File.SetLastWriteTimeUtc(chemin, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Date de l'aperçu {Chemin} non mise à jour.", chemin);
        }
        return chemin;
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

            if (processus.ExitCode != ConvertisseurModele.CodeReussi)
            {
                _echecs.TryAdd(demande.Cle, 0);
                _logger.LogWarning("Aperçu non produit pour {Source} (code {Code}) : {Erreurs}",
                    demande.Source, processus.ExitCode, await erreurs);
                return;
            }

            File.Move(temporaire, destination, overwrite: true);
            _logger.LogInformation("Aperçu produit pour {Source} : {Mesures}", demande.Source, (await sortie).Trim());
            Purger();
            if (!File.Exists(destination))
                _echecs.TryAdd(demande.Cle, 0);
        }
        finally
        {
            Supprimer(temporaire);
            Supprimer(Path.Combine(_dossier, demande.Cle + SuffixeExtraction));
        }
    }

    /// <summary>Supprime les aperçus les moins récemment utilisés au-delà du plafond.</summary>
    private void Purger()
    {
        long total = 0;
        var apercus = new DirectoryInfo(_dossier).GetFiles()
            .Where(f => EstFichierDuService(f.Name, SuffixeApercu))
            .OrderByDescending(f => f.LastWriteTimeUtc);
        foreach (var fichier in apercus)
        {
            total += fichier.Length;
            if (total > _plafond) Supprimer(fichier.FullName);
        }
    }

    /// <summary>Supprime les fichiers temporaires laissés par une exécution précédente.</summary>
    private void SupprimerRestes()
    {
        try
        {
            foreach (var fichier in Directory.GetFiles(_dossier))
            {
                var nom = Path.GetFileName(fichier);
                if (EstFichierDuService(nom, SuffixeTemporaire) || EstFichierDuService(nom, SuffixeExtraction))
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

    /// <summary>Clé de cache, qui change avec la source, sa taille, sa date ou le convertisseur.</summary>
    private static string CalculerCle(string source, string? entree)
    {
        var informations = new FileInfo(source);
        var texte = $"{VersionConvertisseur}|{source}|{informations.Length}|{informations.LastWriteTimeUtc.Ticks}|{entree}|complet";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(texte)));
    }

    /// <summary>Conversion à effectuer.</summary>
    /// <param name="Cle">Clé de cache.</param>
    /// <param name="Source">Chemin du STL ou de l'archive.</param>
    /// <param name="Entree">Nom de l'entrée dans l'archive, ou <c>null</c>.</param>
    private sealed record Demande(string Cle, string Source, string? Entree);
}
