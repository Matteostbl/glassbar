using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GlassBar.Shell;

public enum SettingIconKind
{
    Gear,
    GlassBar,
    Display,
    Sound,
    Bell,
    Battery,
    Storage,
    Bluetooth,
    Printer,
    Mouse,
    Keyboard,
    Wifi,
    Network,
    Palette,
    Apps,
    User,
    Lock,
    Clock,
    Globe,
    Game,
    Shield,
    Update,
    Camera,
    Mic,
    Tool,
    Terminal
}

public sealed record WindowsSettingSearchItem(
    string Title,
    string Category,
    string Target,
    string Keywords,
    SettingIconKind IconKind,
    string? Arguments = null);

public sealed record SettingSearchMatch(WindowsSettingSearchItem Item, int Score);

/// <summary>
/// Curated French + English searchable catalog of Windows 11 Settings (ms-settings:),
/// Windows system tools, and GlassBar settings for Spotlight-style Start Menu search.
/// </summary>
public static class WindowsSettingsCatalog
{
    private sealed record IndexedEntry(
        WindowsSettingSearchItem Item,
        string NormTitle,
        string[] TitleWords,
        string NormAll,
        string[] KeywordWords);

    private static readonly IReadOnlyList<IndexedEntry> Entries = BuildCatalog();

    public static string NormalizeForSearch(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
            else if (c is '-' or '\'' or '’' or '/' or '_' or '.')
                sb.Append(' ');
            else if (char.IsWhiteSpace(c))
                sb.Append(' ');
        }

        // Collapse multiple spaces
        string raw = sb.ToString().Trim();
        if (raw.Length == 0) return string.Empty;

        var collapsed = new StringBuilder(raw.Length);
        bool prevSpace = false;
        foreach (char c in raw)
        {
            if (c == ' ')
            {
                if (!prevSpace) collapsed.Append(' ');
                prevSpace = true;
            }
            else
            {
                collapsed.Append(c);
                prevSpace = false;
            }
        }
        return collapsed.ToString();
    }

    public static int ScoreAppName(string appName, string rawQuery)
    {
        string q = NormalizeForSearch(rawQuery);
        if (q.Length == 0) return 0;

        string normName = NormalizeForSearch(appName);
        if (normName.Length == 0) return 0;

        if (normName == q) return 1020;
        if (normName.StartsWith(q, StringComparison.Ordinal)) return 820;

        string[] words = normName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string w in words)
        {
            if (w.StartsWith(q, StringComparison.Ordinal))
                return 670;
        }

        if (normName.Contains(q, StringComparison.Ordinal))
            return 520;

        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1 && tokens.All(t => normName.Contains(t, StringComparison.Ordinal)))
            return 440;

        return 0;
    }

    public static IReadOnlyList<SettingSearchMatch> Search(string rawQuery, int maxResults = 16)
    {
        string q = NormalizeForSearch(rawQuery);
        if (q.Length == 0)
            return [];

        // Require at least 2 characters for broad keyword matches so 1-letter queries stay focused on titles
        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return [];

        var matches = new List<SettingSearchMatch>();

        foreach (var entry in Entries)
        {
            int score = ScoreEntry(entry, q, tokens);
            if (score > 0)
                matches.Add(new SettingSearchMatch(entry.Item, score));
        }

        matches.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Item.Title, b.Item.Title, StringComparison.CurrentCultureIgnoreCase);
        });

        if (matches.Count > maxResults)
            matches.RemoveRange(maxResults, matches.Count - maxResults);

        return matches;
    }

    private static int ScoreEntry(IndexedEntry entry, string q, string[] tokens)
    {
        if (entry.NormTitle == q)
            return 1000;

        if (entry.NormTitle.StartsWith(q, StringComparison.Ordinal))
            return 800;

        foreach (string w in entry.TitleWords)
        {
            if (w == q) return 720;
            if (w.StartsWith(q, StringComparison.Ordinal)) return 640;
        }

        if (entry.NormTitle.Contains(q, StringComparison.Ordinal))
            return 500;

        // Avoid noisy single-letter keyword hits
        if (q.Length < 2)
            return 0;

        foreach (string kw in entry.KeywordWords)
        {
            if (kw == q) return 460;
            if (kw.StartsWith(q, StringComparison.Ordinal)) return 360;
        }

        if (entry.NormAll.Contains(q, StringComparison.Ordinal))
            return 300;

        if (tokens.Length > 1 && tokens.All(t => entry.NormAll.Contains(t, StringComparison.Ordinal)))
        {
            bool allInTitle = tokens.All(t => entry.NormTitle.Contains(t, StringComparison.Ordinal));
            return allInTitle ? 430 : 250;
        }

        // Also allow "wifi" (without space) to match "wi fi"
        string qCompact = q.Replace(" ", "");
        if (qCompact.Length >= 3)
        {
            string titleCompact = entry.NormTitle.Replace(" ", "");
            if (titleCompact == qCompact) return 960;
            if (titleCompact.StartsWith(qCompact, StringComparison.Ordinal)) return 760;
            if (titleCompact.Contains(qCompact, StringComparison.Ordinal)) return 470;
        }

        return 0;
    }

    public static void Launch(WindowsSettingSearchItem item, Action? onOpenGlassBarSettings = null)
    {
        if (string.Equals(item.Target, "glassbar://settings", StringComparison.OrdinalIgnoreCase))
        {
            onOpenGlassBarSettings?.Invoke();
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = item.Target,
                UseShellExecute = true
            };
            if (!string.IsNullOrWhiteSpace(item.Arguments))
                psi.Arguments = item.Arguments;

            Process.Start(psi);
        }
        catch { }
    }

    private static IReadOnlyList<IndexedEntry> BuildCatalog()
    {
        WindowsSettingSearchItem[] raw =
        [
            // Core Settings & GlassBar
            new("Paramètres", "Système", "ms-settings:",
                "parametres reglages options configuration settings windows systeme", SettingIconKind.Gear),
            new("Réglages GlassBar", "GlassBar", "glassbar://settings",
                "glassbar reglages parametres dock barre des taches apparence theme flou blur transparence epingle", SettingIconKind.GlassBar),

            // Système
            new("Affichage", "Paramètres", "ms-settings:display",
                "ecran affichage resolution echelle moniteur multi ecran luminosite hdr taux rafraichissement hz 144hz orientation display screen monitor", SettingIconKind.Display),
            new("Éclairage nocturne", "Paramètres", "ms-settings:nightlight",
                "eclairage nocturne nuit lumiere bleue filtre ecran night light", SettingIconKind.Display),
            new("Son", "Paramètres", "ms-settings:sound",
                "son audio volume casque micro haut parleur sortie entree peripherique sound speaker", SettingIconKind.Sound),
            new("Mixeur de volume", "Paramètres", "ms-settings:apps-volume",
                "mixeur volume son application mixer audio", SettingIconKind.Sound),
            new("Notifications", "Paramètres", "ms-settings:notifications",
                "notifications alertes bannieres ne pas deranger concentration focus", SettingIconKind.Bell),
            new("Alimentation et batterie", "Paramètres", "ms-settings:powersleep",
                "alimentation batterie veille mise en veille energie arret ecran mode performances power battery sleep", SettingIconKind.Battery),
            new("Stockage", "Paramètres", "ms-settings:storagesense",
                "stockage disque espace libre nettoyer fichiers temporaires corbeille storage disk", SettingIconKind.Storage),
            new("Multitâche", "Paramètres", "ms-settings:multitasking",
                "multitache fenetres ancrer snap bureaux virtuels alt tab", SettingIconKind.Display),
            new("Presse-papiers", "Paramètres", "ms-settings:clipboard",
                "presse papiers copier coller historique clipboard", SettingIconKind.Gear),
            new("Bureau à distance", "Paramètres", "ms-settings:remotedesktop",
                "bureau a distance rdp remote desktop connexion", SettingIconKind.Display),
            new("À propos du PC", "Paramètres", "ms-settings:about",
                "a propos systeme nom ordinateur processeur cpu ram specs version windows informations about", SettingIconKind.Gear),

            // Bluetooth et appareils
            new("Bluetooth et appareils", "Paramètres", "ms-settings:bluetooth",
                "bluetooth appareils peripheriques connecter casque manette ecouteurs enceinte devices", SettingIconKind.Bluetooth),
            new("Imprimantes et scanners", "Paramètres", "ms-settings:printers",
                "imprimante imprimantes scanner imprimer printer", SettingIconKind.Printer),
            new("Souris", "Paramètres", "ms-settings:mousetouchpad",
                "souris pointeur curseur vitesse sensibilite dpi molette clic mouse", SettingIconKind.Mouse),
            new("Pavé tactile", "Paramètres", "ms-settings:devices-touchpad",
                "pave tactile touchpad trackpad gestes", SettingIconKind.Mouse),
            new("Clavier et saisie", "Paramètres", "ms-settings:typing",
                "clavier saisie correction orthographe raccourcis keyboard typing", SettingIconKind.Keyboard),
            new("Appareils USB", "Paramètres", "ms-settings:usb",
                "usb peripheriques port cable", SettingIconKind.Gear),

            // Réseau et Internet
            new("Wi-Fi", "Paramètres", "ms-settings:network-wifi",
                "wifi wi fi sans fil reseau internet connexion wireless", SettingIconKind.Wifi),
            new("Ethernet", "Paramètres", "ms-settings:network-ethernet",
                "ethernet cable reseau filaire internet lan", SettingIconKind.Network),
            new("Réseau et Internet", "Paramètres", "ms-settings:network-status",
                "reseau internet connexion ip dns carte reseau statut network", SettingIconKind.Network),
            new("VPN", "Paramètres", "ms-settings:network-vpn",
                "vpn reseau prive virtuel connexion", SettingIconKind.Network),
            new("Proxy", "Paramètres", "ms-settings:network-proxy",
                "proxy serveur reseau internet", SettingIconKind.Network),
            new("Point d'accès mobile", "Paramètres", "ms-settings:network-mobilehotspot",
                "partage connexion hotspot point acces mobile wifi", SettingIconKind.Wifi),

            // Personnalisation
            new("Arrière-plan", "Personnalisation", "ms-settings:personalization-background",
                "fond ecran arriere plan wallpaper image bureau personnalisation background", SettingIconKind.Palette),
            new("Couleurs et thème", "Personnalisation", "ms-settings:colors",
                "couleurs theme sombre clair dark light accentuation transparence personnalisation", SettingIconKind.Palette),
            new("Thèmes Windows", "Personnalisation", "ms-settings:themes",
                "themes personnalisation curseur sons bureau", SettingIconKind.Palette),
            new("Écran de verrouillage", "Personnalisation", "ms-settings:lockscreen",
                "ecran verrouillage veille lockscreen fond", SettingIconKind.Lock),
            new("Polices", "Personnalisation", "ms-settings:fonts",
                "polices typographie font fonts", SettingIconKind.Palette),
            new("Barre des tâches", "Personnalisation", "ms-settings:taskbar",
                "barre des taches taskbar windows", SettingIconKind.Palette),
            new("Menu Démarrer", "Personnalisation", "ms-settings:personalization-start",
                "menu demarrer start windows", SettingIconKind.Palette),

            // Applications
            new("Applications installées", "Applications", "ms-settings:appsfeatures",
                "applications installer desinstaller supprimer programmes logiciels apps uninstall", SettingIconKind.Apps),
            new("Applications par défaut", "Applications", "ms-settings:defaultapps",
                "applications par defaut navigateur ouvrir avec extension fichier default apps", SettingIconKind.Apps),
            new("Applications au démarrage", "Applications", "ms-settings:startupapps",
                "demarrage lancement boot startup ouvrir au demarrage autostart", SettingIconKind.Apps),

            // Comptes
            new("Comptes", "Paramètres", "ms-settings:yourinfo",
                "compte comptes utilisateur profil microsoft avatar account", SettingIconKind.User),
            new("Options de connexion", "Paramètres", "ms-settings:signinoptions",
                "mot de passe code pin windows hello empreinte visage connexion securite password", SettingIconKind.Lock),

            // Heure et langue
            new("Date et heure", "Paramètres", "ms-settings:dateandtime",
                "date heure horloge fuseau horaire calendrier time clock", SettingIconKind.Clock),
            new("Langue et région", "Paramètres", "ms-settings:regionlanguage",
                "langue clavier azerty qwerty region francais anglais language", SettingIconKind.Globe),

            // Jeux & Accessibilité
            new("Mode Jeu", "Jeux", "ms-settings:gaming-gamemode",
                "jeu jeux gaming mode jeu fps performances game", SettingIconKind.Game),
            new("Captures de jeu", "Jeux", "ms-settings:gaming-gamedvr",
                "capture enregistrement ecran jeu xbox game bar video", SettingIconKind.Game),
            new("Accessibilité", "Paramètres", "ms-settings:easeofaccess-display",
                "accessibilite taille texte loupe contraste narrateur ergonomie", SettingIconKind.Gear),

            // Confidentialité et sécurité
            new("Sécurité Windows", "Sécurité", "windowsdefender:",
                "securite antivirus windows defender virus protection menace analyse malware", SettingIconKind.Shield),
            new("Pare-feu et réseau", "Sécurité", "ms-settings:windowsdefender",
                "pare feu firewall securite reseau protection defender", SettingIconKind.Shield),
            new("Confidentialité", "Sécurité", "ms-settings:privacy",
                "confidentialite vie privee autorisations permissions privacy", SettingIconKind.Shield),
            new("Caméra", "Confidentialité", "ms-settings:privacy-webcam",
                "camera webcam video confidentialite autorisation", SettingIconKind.Camera),
            new("Microphone", "Confidentialité", "ms-settings:privacy-microphone",
                "micro microphone audio enregistrement confidentialite autorisation", SettingIconKind.Mic),
            new("Localisation", "Confidentialité", "ms-settings:privacy-location",
                "localisation gps position carte location", SettingIconKind.Globe),

            // Windows Update & Récupération
            new("Windows Update", "Mise à jour", "ms-settings:windowsupdate",
                "mise a jour mises a jour update windows update telecharger pilotes", SettingIconKind.Update),
            new("Récupération", "Système", "ms-settings:recovery",
                "recuperation reinitialiser restaurer redemarrage avance reset recovery", SettingIconKind.Update),
            new("Espace développeurs", "Système", "ms-settings:developers",
                "developpeur mode developpeur dev terminal", SettingIconKind.Terminal),

            // Outils Windows classiques
            new("Gestionnaire des tâches", "Outil Windows", "taskmgr.exe",
                "gestionnaire taches task manager performances processus cpu ram gpu demarrage", SettingIconKind.Tool),
            new("Panneau de configuration", "Outil Windows", "control.exe",
                "panneau de configuration control panel classique options", SettingIconKind.Tool),
            new("Gestionnaire de périphériques", "Outil Windows", "devmgmt.msc",
                "gestionnaire peripheriques pilotes drivers materiel device manager", SettingIconKind.Tool),
            new("Gestion des disques", "Outil Windows", "diskmgmt.msc",
                "gestion disques partitions formater ssd hdd volume disk management", SettingIconKind.Storage),
            new("Services Windows", "Outil Windows", "services.msc",
                "services processus arriere plan demarrage windows", SettingIconKind.Tool),
            new("Connexions réseau", "Outil Windows", "ncpa.cpl",
                "connexions reseau adaptateur carte ethernet wifi ip dns ncpa", SettingIconKind.Network),
            new("Son (classique)", "Outil Windows", "mmsys.cpl",
                "son audio peripheriques lecture enregistrement classique mmsys", SettingIconKind.Sound),
            new("Désinstaller un programme", "Outil Windows", "appwiz.cpl",
                "programmes fonctionnalites desinstaller supprimer logiciel appwiz", SettingIconKind.Apps),
            new("Variables d'environnement", "Outil Windows", "rundll32.exe",
                "variables environnement path systeme avance env", SettingIconKind.Tool, "sysdm.cpl,EditEnvironmentVariables"),
            new("Invite de commandes", "Outil Windows", "cmd.exe",
                "cmd invite de commandes terminal console dos", SettingIconKind.Terminal),
            new("PowerShell", "Outil Windows", "powershell.exe",
                "powershell terminal console script", SettingIconKind.Terminal),
            new("Éditeur du Registre", "Outil Windows", "regedit.exe",
                "registre regedit registry cle", SettingIconKind.Tool),
            new("Capture d'écran", "Outil Windows", "ms-screenclip:",
                "capture ecran screenshot snipping tool photo", SettingIconKind.Camera)
        ];

        var result = new List<IndexedEntry>(raw.Length);
        foreach (var item in raw)
        {
            string normTitle = NormalizeForSearch(item.Title);
            string normCat = NormalizeForSearch(item.Category);
            string normKw = NormalizeForSearch(item.Keywords);
            string normAll = $"{normTitle} {normCat} {normKw}".Trim();

            result.Add(new IndexedEntry(
                item,
                normTitle,
                normTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                normAll,
                normKw.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }

        return result;
    }
}
