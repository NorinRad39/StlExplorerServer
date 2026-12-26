using System.Globalization;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Maillage indexé dessiné avec un seul matériau.</summary>
/// <param name="Positions">Trois flottants par sommet.</param>
/// <param name="Couleurs">Trois composantes linéaires par sommet, ou <c>null</c>.</param>
/// <param name="Normales">Trois flottants par sommet, ou <c>null</c>.</param>
/// <param name="Indices">Trois index par triangle.</param>
/// <param name="Materiau">Rang du matériau dans la scène, ou <c>null</c>.</param>
internal sealed record Primitive(float[] Positions, float[]? Couleurs, float[]? Normales, uint[] Indices, int? Materiau)
{
    /// <summary>Nombre de sommets.</summary>
    public int NombreSommets => Positions.Length / 3;

    /// <summary>Nombre de triangles.</summary>
    public int NombreTriangles => Indices.Length / 3;
}

/// <summary>Objet dessinable, partagé entre ses instances.</summary>
/// <param name="Primitives">Parties du maillage, une par matériau.</param>
internal sealed record Maillage(List<Primitive> Primitives);

/// <summary>Matériau d'une primitive.</summary>
/// <param name="Nom">Nom du matériau, ou <c>null</c>.</param>
/// <param name="CouleurLineaire4">Rouge, vert, bleu et opacité, en espace linéaire.</param>
/// <param name="Rugosite">Rugosité du matériau.</param>
/// <param name="Metal">Caractère métallique du matériau.</param>
internal sealed record Materiau(string? Nom, float[] CouleurLineaire4, float Rugosite, float Metal);

/// <summary>Nœud de l'arbre de la scène.</summary>
/// <param name="Matrice">Matrice 4x4 en colonne majeure, ou <c>null</c> pour l'identité.</param>
/// <param name="Maillage">Rang du maillage dessiné, ou <c>null</c>.</param>
/// <param name="Enfants">Nœuds enfants.</param>
internal sealed record Noeud(float[]? Matrice, int? Maillage, List<Noeud> Enfants);

/// <summary>Scène commune aux formats préparés, entre la lecture et l'encodage.</summary>
/// <param name="Maillages">Maillages distincts.</param>
/// <param name="Materiaux">Matériaux distincts.</param>
/// <param name="Racines">Nœuds de premier niveau.</param>
/// <param name="TrianglesAffiches">Nombre de triangles dessinés, chaque instance comptée.</param>
internal sealed record SceneModele(
    List<Maillage> Maillages, List<Materiau> Materiaux, List<Noeud> Racines, long TrianglesAffiches)
{
    /// <summary>Scène d'une seule primitive sans matériau.</summary>
    public static SceneModele Unique(Primitive primitive) =>
        new([new Maillage([primitive])], [], [new Noeud(null, 0, [])], primitive.NombreTriangles);

    /// <summary>Compte les instances de chaque maillage dans l'arbre.</summary>
    public int[] CompterInstances()
    {
        var instances = new int[Maillages.Count];
        var pile = new Stack<Noeud>(Racines);
        while (pile.TryPop(out var noeud))
        {
            if (noeud.Maillage is { } rang) instances[rang]++;
            foreach (var enfant in noeud.Enfants) pile.Push(enfant);
        }
        return instances;
    }
}

/// <summary>Fichier qu'aucun aperçu ne reproduirait fidèlement : le viewer garde l'original.</summary>
internal sealed class FormatNonGereException(string message) : Exception(message);

/// <summary>Opérations sur les sommets, communes aux lecteurs et à l'allègement.</summary>
internal static class Geometrie
{
    /// <summary>Nombre maximal de triangles accepté.</summary>
    public const long TrianglesMaximum = 16_000_000;

    /// <summary>Fusionne les sommets identiques puis optimise l'ordre des triangles et des sommets.</summary>
    /// <param name="coins">Un sommet par coin de triangle, libérés dès qu'ils ont été recopiés.</param>
    /// <param name="largeur">Nombre de flottants par sommet.</param>
    public static (float[] Sommets, uint[] Indices) Fusionner(ref float[]? coins, int largeur)
    {
        var nombre = coins!.Length / largeur;
        var taille = (nuint)(largeur * sizeof(float));
        var correspondance = new uint[nombre];
        var uniques = (int)Meshopt.meshopt_generateVertexRemap(
            correspondance, null, (nuint)nombre, coins, (nuint)nombre, taille);

        var indices = new uint[nombre];
        Meshopt.meshopt_remapIndexBuffer(indices, null, (nuint)nombre, correspondance);
        var sommets = new float[uniques * largeur];
        Meshopt.meshopt_remapVertexBuffer(sommets, coins, (nuint)nombre, taille, correspondance);
        coins = null;

        return (Optimiser(sommets, largeur, indices), indices);
    }

    /// <summary>Optimise l'ordre des triangles et des sommets.</summary>
    /// <param name="sommets">Sommets entrelacés, réécrits.</param>
    /// <param name="largeur">Nombre de flottants par sommet.</param>
    /// <param name="indices">Index des triangles, réécrits.</param>
    /// <returns>Les sommets utilisés, dans leur ordre d'utilisation.</returns>
    public static float[] Optimiser(float[] sommets, int largeur, uint[] indices)
    {
        var nombreSommets = (nuint)(sommets.Length / largeur);
        Meshopt.meshopt_optimizeVertexCache(indices, indices, (nuint)indices.Length, nombreSommets);
        var utilises = (int)Meshopt.meshopt_optimizeVertexFetch(
            sommets, indices, (nuint)indices.Length, sommets, nombreSommets, (nuint)(largeur * sizeof(float)));
        if (utilises * largeur < sommets.Length) Array.Resize(ref sommets, utilises * largeur);
        return sommets;
    }

    /// <summary>Extrait trois colonnes consécutives de sommets entrelacés.</summary>
    public static float[] Extraire(float[] sommets, int largeur, int debut)
    {
        if (largeur == 3) return sommets;
        var nombre = sommets.Length / largeur;
        var resultat = new float[nombre * 3];
        for (var i = 0; i < nombre; i++)
            Array.Copy(sommets, i * largeur + debut, resultat, i * 3, 3);
        return resultat;
    }

    /// <summary>Entrelace des positions et un attribut de trois flottants.</summary>
    public static float[] Entrelacer(float[] positions, float[] attributs)
    {
        var nombre = positions.Length / 3;
        var sommets = new float[nombre * 6];
        for (var i = 0; i < nombre; i++)
        {
            Array.Copy(positions, i * 3, sommets, i * 6, 3);
            Array.Copy(attributs, i * 3, sommets, i * 6 + 3, 3);
        }
        return sommets;
    }

    /// <summary>Calcule le milieu de la boîte englobante de plusieurs tableaux de positions.</summary>
    public static float[] Centre(IEnumerable<float[]> tableaux)
    {
        float[] min = [float.MaxValue, float.MaxValue, float.MaxValue];
        float[] max = [float.MinValue, float.MinValue, float.MinValue];
        foreach (var positions in tableaux)
        {
            for (var i = 0; i < positions.Length; i++)
            {
                var axe = i % 3;
                min[axe] = Math.Min(min[axe], positions[i]);
                max[axe] = Math.Max(max[axe], positions[i]);
            }
        }
        return
        [
            (float)(((double)min[0] + max[0]) / 2),
            (float)(((double)min[1] + max[1]) / 2),
            (float)(((double)min[2] + max[2]) / 2)
        ];
    }

    /// <summary>Retranche un centre à des positions.</summary>
    public static void Deplacer(float[] positions, float[] centre)
    {
        for (var i = 0; i < positions.Length; i++) positions[i] -= centre[i % 3];
    }

    /// <summary>Lit un nombre fini et remplace le zéro négatif par zéro.</summary>
    public static float Nombre(string? texte)
    {
        if (!float.TryParse(texte, NumberStyles.Float, CultureInfo.InvariantCulture, out var valeur)
            || !float.IsFinite(valeur))
            throw new FormatNonGereException("valeur numérique invalide.");
        return valeur == 0f ? 0f : valeur;
    }

    /// <summary>Lit un entier.</summary>
    public static int Entier(string? texte)
    {
        if (!int.TryParse(texte, NumberStyles.Integer, CultureInfo.InvariantCulture, out var valeur))
            throw new FormatNonGereException("index invalide.");
        return valeur;
    }
}
