using System.Buffers.Binary;
using System.Globalization;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Lecture d'un fichier STL, binaire ou ASCII, en liste de sommets.</summary>
internal static class LectureStl
{
    /// <summary>Nombre maximal de triangles acceptés.</summary>
    private const long TrianglesMaximum = 16_000_000;

    /// <summary>Taille de l'en-tête d'un STL binaire, compteur de triangles compris.</summary>
    private const int TailleEntete = 84;

    /// <summary>Taille d'un triangle dans un STL binaire.</summary>
    private const int TailleTriangle = 50;

    /// <summary>Nombre de triangles lus à chaque accès au fichier binaire.</summary>
    private const int TrianglesParBloc = 4096;

    /// <summary>Lit les sommets d'un STL, neuf flottants par triangle.</summary>
    /// <returns>Les sommets, ou <c>null</c> si le plafond de triangles est dépassé.</returns>
    /// <exception cref="InvalidDataException">Fichier illisible, tronqué ou coordonnées non finies.</exception>
    public static float[]? Lire(string chemin)
    {
        using var flux = File.OpenRead(chemin);
        var entete = new byte[TailleEntete];
        var lus = flux.ReadAtLeast(entete, TailleEntete, throwOnEndOfStream: false);
        var complet = lus == TailleEntete;
        long triangles = complet ? BinaryPrimitives.ReadUInt32LittleEndian(entete.AsSpan(80)) : 0;
        var longueurAttendue = TailleEntete + TailleTriangle * triangles;

        if (complet && longueurAttendue == flux.Length) return LireBinaire(flux, triangles);
        if (entete.AsSpan(0, lus).StartsWith("solid"u8)) return LireAscii(chemin);
        if (complet && flux.Length > longueurAttendue) return LireBinaire(flux, triangles);
        throw new InvalidDataException("STL tronqué ou non reconnu.");
    }

    /// <summary>Lit les triangles d'un STL binaire, le flux étant placé après l'en-tête.</summary>
    private static float[]? LireBinaire(Stream flux, long triangles)
    {
        if (triangles > TrianglesMaximum) return null;
        if (triangles == 0) throw new InvalidDataException("STL sans triangle.");

        var sommets = new float[triangles * 9];
        var bloc = new byte[TailleTriangle * TrianglesParBloc];
        var position = 0;
        for (long restants = triangles; restants > 0; restants -= TrianglesParBloc)
        {
            var nombre = (int)Math.Min(restants, TrianglesParBloc);
            flux.ReadExactly(bloc, 0, nombre * TailleTriangle);
            for (var t = 0; t < nombre; t++)
            {
                var debut = t * TailleTriangle + 12;
                for (var i = 0; i < 9; i++)
                    sommets[position++] = Normaliser(BinaryPrimitives.ReadSingleLittleEndian(bloc.AsSpan(debut + i * 4)));
            }
        }
        return sommets;
    }

    /// <summary>Lit les lignes <c>vertex x y z</c> d'un STL ASCII.</summary>
    private static float[]? LireAscii(string chemin)
    {
        var sommets = new float[9 * 1024];
        var nombre = 0;
        foreach (var ligne in File.ReadLines(chemin))
        {
            if (!ligne.AsSpan().TrimStart().StartsWith("vertex")) continue;
            var morceaux = ligne.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (morceaux.Length < 4 || morceaux[0] != "vertex")
                throw new InvalidDataException("Ligne de sommet STL invalide.");
            if (nombre >= TrianglesMaximum * 9) return null;
            if (nombre + 3 > sommets.Length) Array.Resize(ref sommets, sommets.Length * 2);
            for (var i = 1; i <= 3; i++)
                sommets[nombre++] = Normaliser(float.Parse(morceaux[i], NumberStyles.Float, CultureInfo.InvariantCulture));
        }
        if (nombre == 0 || nombre % 9 != 0) throw new InvalidDataException("STL ASCII incomplet.");
        Array.Resize(ref sommets, nombre);
        return sommets;
    }

    /// <summary>Refuse les valeurs non finies et remplace le zéro négatif par zéro.</summary>
    private static float Normaliser(float valeur)
    {
        if (!float.IsFinite(valeur)) throw new InvalidDataException("Coordonnée STL non finie.");
        return valeur == 0f ? 0f : valeur;
    }
}
