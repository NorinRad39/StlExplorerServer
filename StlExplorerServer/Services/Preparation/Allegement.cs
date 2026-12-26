namespace StlExplorerServer.Services.Preparation;

/// <summary>Décimation d'une grosse scène pour l'aperçu allégé.</summary>
internal static class Allegement
{
    /// <summary>Nombre de triangles visé pour la version allégée.</summary>
    private const int TrianglesCibleAllege = 300_000;

    /// <summary>Nombre de triangles au-delà duquel une version allégée est produite.</summary>
    private const int SeuilDecimationTriangles = 600_000;

    /// <summary>Nombre maximal de triangles accepté pour la version allégée.</summary>
    private const int TrianglesMaximumAllege = 450_000;

    /// <summary>Nombre minimal de triangles accepté pour la version allégée.</summary>
    private const int TrianglesMinimumAllege = 1_000;

    /// <summary>Nombre de triangles en dessous duquel une primitive reste intacte.</summary>
    private const int TrianglesPrimitiveIntacte = 200;

    /// <summary>Option de meshoptimizer qui interdit de déplacer les bords.</summary>
    private const uint OptionBordsVerrouilles = 1 << 0;

    /// <summary>Option de meshoptimizer qui autorise la suppression des petites pièces détachées.</summary>
    private const uint OptionElagage = 1 << 3;

    /// <summary>Option de meshoptimizer qui autorise les réductions à travers les arêtes d'attributs.</summary>
    private const uint OptionPermissive = 1 << 5;

    /// <summary>Réglages d'une tentative de décimation.</summary>
    /// <param name="Methode">Nom reporté dans le journal.</param>
    /// <param name="Erreur">Erreur maximale tolérée.</param>
    /// <param name="VerrouillerBords">Verrouille les bords des objets à plusieurs primitives.</param>
    /// <param name="Permissif">Autorise les réductions à travers les arêtes de normales.</param>
    /// <param name="Elaguer">Supprime les petites pièces des objets à une seule primitive.</param>
    /// <param name="SansTopologie">Utilise la décimation sans respect de la topologie.</param>
    private sealed record Essai(
        string Methode, float Erreur, bool VerrouillerBords = false,
        bool Permissif = false, bool Elaguer = false, bool SansTopologie = false);

    /// <summary>Produit une version décimée d'une grosse scène, sans modifier l'original.</summary>
    /// <param name="scene">Scène complète.</param>
    /// <param name="methode">Méthode retenue, ou « aucune ».</param>
    /// <returns>La scène allégée, ou <c>null</c> si la scène est trop petite ou irréductible.</returns>
    public static SceneModele? Alleger(SceneModele scene, out string methode)
    {
        methode = "aucune";
        if (scene.TrianglesAffiches <= SeuilDecimationTriangles) return null;

        var instances = scene.CompterInstances();
        var essais = new List<Essai> { new("simplify", 0.01f, VerrouillerBords: true, Permissif: true) };
        if (scene.Maillages.Any(m => m.Primitives.Count > 1)) essais.Add(new("bords", 0.05f));
        if (scene.Maillages.Any(m => m.Primitives.Any(p => p.Normales != null)))
            essais.Add(new("permissive", 0.05f, Permissif: true));
        if (scene.Maillages.Any(m => m.Primitives.Count == 1))
            essais.Add(new("prune", 0.05f, Permissif: true, Elaguer: true));

        uint[][][] indices = [];
        long total = 0;
        var retenue = methode;
        foreach (var essai in essais)
        {
            indices = Simplifier(scene, essai);
            total = Compter(indices, instances);
            retenue = essai.Methode;
            if (total <= TrianglesMaximumAllege) break;
        }

        if (!EstAcceptable(total))
        {
            indices = Simplifier(scene, new Essai("sloppy", 1f, SansTopologie: true));
            total = Compter(indices, instances);
            retenue = "sloppy";
            if (!EstAcceptable(total)) return null;
        }

        var maillages = scene.Maillages
            .Select((m, i) => new Maillage(m.Primitives.Select((p, j) => Reconstruire(p, indices[i][j])).ToList()))
            .ToList();
        methode = retenue;
        return scene with { Maillages = maillages, TrianglesAffiches = total };
    }

    /// <summary>Indique si un nombre de triangles donne une version allégée utilisable.</summary>
    private static bool EstAcceptable(long triangles) =>
        triangles >= TrianglesMinimumAllege && triangles <= TrianglesMaximumAllege;

    /// <summary>Compte les triangles affichés, chaque instance comptée.</summary>
    private static long Compter(uint[][][] indices, int[] instances) =>
        indices.Select((m, i) => instances[i] * m.Sum(p => (long)p.Length / 3)).Sum();

    /// <summary>Calcule les nouveaux index de chaque primitive.</summary>
    private static uint[][][] Simplifier(SceneModele scene, Essai essai) =>
        scene.Maillages
            .Select(m => m.Primitives
                .Select(p => Simplifier(p, m.Primitives.Count == 1, scene.TrianglesAffiches, essai))
                .ToArray())
            .ToArray();

    /// <summary>Décime une primitive en proportion de la scène.</summary>
    /// <returns>Les nouveaux index, ou ceux d'origine si la primitive reste intacte.</returns>
    private static uint[] Simplifier(Primitive primitive, bool seule, long trianglesAffiches, Essai essai)
    {
        if (primitive.NombreTriangles < TrianglesPrimitiveIntacte) return primitive.Indices;

        var destination = new uint[primitive.Indices.Length];
        var nombreSource = (nuint)primitive.Indices.Length;
        var nombreSommets = (nuint)primitive.NombreSommets;
        var cible = (nuint)((long)primitive.NombreTriangles * TrianglesCibleAllege / trianglesAffiches * 3);
        var attributs = primitive.Couleurs ?? primitive.Normales;

        var options = 0u;
        if (essai.VerrouillerBords && !seule) options |= OptionBordsVerrouilles;
        if (essai.Permissif && primitive.Normales != null) options |= OptionPermissive;
        if (essai.Elaguer && seule) options |= OptionElagage;

        int nombre;
        if (essai.SansTopologie)
        {
            nombre = (int)Meshopt.meshopt_simplifySloppy(
                destination, primitive.Indices, nombreSource, primitive.Positions, nombreSommets, 12,
                null, cible, essai.Erreur, out _);
        }
        else if (attributs == null)
        {
            nombre = (int)Meshopt.meshopt_simplify(
                destination, primitive.Indices, nombreSource, primitive.Positions, nombreSommets, 12,
                cible, essai.Erreur, options, out _);
        }
        else
        {
            var poids = primitive.Couleurs != null ? 1f : 0.5f;
            nombre = (int)Meshopt.meshopt_simplifyWithAttributes(
                destination, primitive.Indices, nombreSource, primitive.Positions, nombreSommets, 12,
                attributs, 12, [poids, poids, poids], 3, null, cible, essai.Erreur, options, out _);
        }
        return nombre == 0 ? primitive.Indices : destination.AsSpan(0, nombre).ToArray();
    }

    /// <summary>Réordonne les triangles décimés et ne garde que les sommets utilisés.</summary>
    private static Primitive Reconstruire(Primitive primitive, uint[] indices)
    {
        if (ReferenceEquals(indices, primitive.Indices)) return primitive;

        var attributs = primitive.Couleurs ?? primitive.Normales;
        var largeur = attributs == null ? 3 : 6;
        var sommets = attributs == null
            ? (float[])primitive.Positions.Clone()
            : Geometrie.Entrelacer(primitive.Positions, attributs);
        sommets = Geometrie.Optimiser(sommets, largeur, indices);

        var reduits = attributs == null ? null : Geometrie.Extraire(sommets, largeur, 3);
        return new Primitive(
            Geometrie.Extraire(sommets, largeur, 0),
            primitive.Couleurs == null ? null : reduits,
            primitive.Normales == null ? null : reduits,
            indices,
            primitive.Materiau);
    }
}
