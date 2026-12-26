namespace StlExplorerServer.Services.Preparation;

/// <summary>Lecture de la géométrie d'un OBJ, selon les règles d'OBJLoader.</summary>
internal static class LectureObj
{
    /// <summary>Index de normale d'un coin qui reçoit la normale de sa face.</summary>
    private const int NormaleDeFace = -1;

    /// <summary>Positions, normales et coins de triangles lus dans le fichier.</summary>
    private sealed class Contenu
    {
        /// <summary>Trois flottants par ligne <c>v</c>.</summary>
        public readonly List<float> Positions = [];

        /// <summary>Trois flottants par ligne <c>vn</c>.</summary>
        public readonly List<float> Normales = [];

        /// <summary>Index de position de chaque coin.</summary>
        public readonly List<int> CoinsPositions = [];

        /// <summary>Index de normale de chaque coin, ou <see cref="NormaleDeFace"/>.</summary>
        public readonly List<int> CoinsNormales = [];

        /// <summary>Indique si au moins un coin utilise une normale du fichier.</summary>
        public bool AvecNormales;
    }

    /// <summary>Lit un OBJ en une seule primitive centrée, sans couleurs ni matériaux.</summary>
    /// <exception cref="FormatNonGereException">Contenu que l'aperçu ne reproduirait pas.</exception>
    public static SceneModele Lire(string chemin)
    {
        var contenu = new Contenu();
        var suite = string.Empty;
        foreach (var brute in File.ReadLines(chemin))
        {
            if (brute.EndsWith('\\'))
            {
                suite += brute[..^1];
                continue;
            }
            LireLigne(suite.Length == 0 ? brute : suite + brute, contenu);
            suite = string.Empty;
        }
        if (suite.Length > 0) LireLigne(suite, contenu);
        if (contenu.CoinsPositions.Count == 0) throw new FormatNonGereException("OBJ sans face.");

        var largeur = contenu.AvecNormales ? 6 : 3;
        float[]? coins = Deplier(contenu, largeur);
        var (sommets, indices) = Geometrie.Fusionner(ref coins, largeur);
        var positions = Geometrie.Extraire(sommets, largeur, 0);
        var normales = contenu.AvecNormales ? Geometrie.Extraire(sommets, largeur, 3) : null;
        Geometrie.Deplacer(positions, Geometrie.Centre([positions]));
        return SceneModele.Unique(new Primitive(positions, null, normales, indices, null));
    }

    /// <summary>Interprète une ligne du fichier.</summary>
    private static void LireLigne(string brute, Contenu contenu)
    {
        var ligne = brute.TrimStart();
        if (ligne.Length == 0) return;
        switch (ligne[0])
        {
            case 'v':
                var morceaux = ligne.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (morceaux[0] == "v") AjouterVecteur(contenu.Positions, morceaux);
                else if (morceaux[0] == "vn") AjouterVecteur(contenu.Normales, morceaux);
                break;
            case 'f':
                LireFace(ligne[1..], contenu);
                break;
            case 'l':
            case 'p':
                throw new FormatNonGereException("OBJ avec des lignes ou des points.");
        }
    }

    /// <summary>Ajoute les trois composantes d'une ligne <c>v</c> ou <c>vn</c>.</summary>
    private static void AjouterVecteur(List<float> destination, string[] morceaux)
    {
        if (morceaux.Length < 4) throw new FormatNonGereException("ligne de sommet incomplète.");
        for (var i = 1; i <= 3; i++) destination.Add(Geometrie.Nombre(morceaux[i]));
    }

    /// <summary>Triangule une face en éventail autour de son premier sommet.</summary>
    private static void LireFace(string donnees, Contenu contenu)
    {
        var sommets = donnees.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split('/'))
            .ToArray();
        for (var j = 1; j < sommets.Length - 1; j++)
        {
            if (contenu.CoinsPositions.Count >= Geometrie.TrianglesMaximum * 3)
                throw new FormatNonGereException("trop de triangles.");

            var avecNormales = sommets[0].Length > 2 && sommets[0][2].Length > 0;
            contenu.AvecNormales |= avecNormales;
            string[][] triangle = [sommets[0], sommets[j], sommets[j + 1]];
            foreach (var coin in triangle)
            {
                contenu.CoinsPositions.Add(Resoudre(coin[0], contenu.Positions.Count / 3));
                contenu.CoinsNormales.Add(avecNormales
                    ? Resoudre(coin.Length > 2 ? coin[2] : null, contenu.Normales.Count / 3)
                    : NormaleDeFace);
            }
        }
    }

    /// <summary>Convertit un index OBJ, absolu à partir de 1 ou négatif, en index à partir de 0.</summary>
    private static int Resoudre(string? texte, int nombre)
    {
        var index = Geometrie.Entier(texte);
        var resultat = index >= 0 ? index - 1 : index + nombre;
        if (resultat < 0 || resultat >= nombre) throw new FormatNonGereException("index hors bornes.");
        return resultat;
    }

    /// <summary>Produit un sommet par coin : position, puis normale le cas échéant.</summary>
    private static float[] Deplier(Contenu contenu, int largeur)
    {
        var nombre = contenu.CoinsPositions.Count;
        var coins = new float[nombre * largeur];
        Span<float> face = stackalloc float[3];
        for (var c = 0; c < nombre; c++)
        {
            var position = contenu.CoinsPositions[c] * 3;
            for (var k = 0; k < 3; k++) coins[c * largeur + k] = contenu.Positions[position + k];
            if (largeur == 3) continue;

            var normale = contenu.CoinsNormales[c];
            if (normale == NormaleDeFace)
            {
                CalculerNormaleDeFace(contenu, c - c % 3, face);
                for (var k = 0; k < 3; k++) coins[c * largeur + 3 + k] = face[k];
            }
            else
            {
                Normaliser(
                    contenu.Normales[normale * 3], contenu.Normales[normale * 3 + 1], contenu.Normales[normale * 3 + 2],
                    coins.AsSpan(c * largeur + 3, 3));
            }
        }
        return coins;
    }

    /// <summary>Calcule la normale du triangle dont le premier coin est donné.</summary>
    private static void CalculerNormaleDeFace(Contenu contenu, int premier, Span<float> destination)
    {
        var p = contenu.Positions;
        var a = contenu.CoinsPositions[premier] * 3;
        var b = contenu.CoinsPositions[premier + 1] * 3;
        var c = contenu.CoinsPositions[premier + 2] * 3;

        double ux = (double)p[c] - p[b], uy = (double)p[c + 1] - p[b + 1], uz = (double)p[c + 2] - p[b + 2];
        double vx = (double)p[a] - p[b], vy = (double)p[a + 1] - p[b + 1], vz = (double)p[a + 2] - p[b + 2];

        Normaliser(uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx, destination);
    }

    /// <summary>Écrit un vecteur ramené à la longueur 1, ou nul s'il l'est déjà.</summary>
    private static void Normaliser(double x, double y, double z, Span<float> destination)
    {
        var longueur = Math.Sqrt(x * x + y * y + z * z);
        var facteur = longueur > 0 ? 1 / longueur : 0;
        destination[0] = (float)(x * facteur) + 0f;
        destination[1] = (float)(y * facteur) + 0f;
        destination[2] = (float)(z * facteur) + 0f;
    }
}
