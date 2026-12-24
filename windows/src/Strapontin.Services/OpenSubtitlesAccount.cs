using System.Reflection;
using Strapontin.Core;

namespace Strapontin.Services;

/// Compte OpenSubtitles facultatif (comme sur Mac) : sans compte, 5 téléchargements par jour ; avec un compte gratuit,
/// 20. L'identifiant est dans defaults.json, le mot de passe dans un fichier à part des données de l'app, le jeton de
/// connexion en mémoire seulement.
public sealed class OpenSubtitlesAccount : Observable
{
    public static OpenSubtitlesAccount Shared { get; } = new();
    const string UserKey = "openSubtitlesUser";

    string username;
    bool connected;
    string? status;
    int? allowed, remaining;
    DateTimeOffset? resetAt;
    string? token;
    DateTime lastAttempt = DateTime.MinValue;

    public string Username { get => username; private set => Set(ref username, value); }
    public bool Connected { get => connected; private set => Set(ref connected, value); }
    /// Message de la dernière tentative de connexion.
    public string? Status { get => status; private set => Set(ref status, value); }
    public int? Allowed { get => allowed; private set => Set(ref allowed, value); }
    public int? Remaining { get => remaining; private set => Set(ref remaining, value); }
    public DateTimeOffset? ResetAt { get => resetAt; private set => Set(ref resetAt, value); }

    static string PasswordPath => AppPaths.File("opensubtitles-password");

    OpenSubtitlesAccount() { username = Defaults.Get<string>(UserKey) ?? ""; }

    public bool HasCredentials => Username.Length > 0 && SecretFile.Read(PasswordPath) != null;

    public static string UserAgent =>
        $"Strapontin v{(Assembly.GetEntryAssembly()?.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0")}";

    /// Un client prêt : connecté au compte s'il y en a un (connexion faite au besoin), sinon anonyme. null sans clé.
    public async Task<OpenSubtitlesClient?> Client()
    {
        var key = AppSettings.Shared.EffectiveOpenSubtitlesKey;
        if (key.Length == 0) return null;
        var c = new OpenSubtitlesClient(key, UserAgent, token);
        // pas plus d'une tentative par minute après un échec (l'API limite les connexions)
        if (token == null && HasCredentials && DateTime.UtcNow - lastAttempt > TimeSpan.FromMinutes(1)) await Login(c);
        c.Token = token;
        return c;
    }

    async Task Login(OpenSubtitlesClient c)
    {
        if (SecretFile.Read(PasswordPath) is not { } pw || Username.Length == 0) return;
        lastAttempt = DateTime.UtcNow;
        try
        {
            var (tok, perDay) = await c.Login(Username, pw);
            await UiThread.Switch();
            token = tok;
            Allowed = perDay;
            Connected = true;
            Status = "Connecté" + (perDay is { } n ? $" : {n} téléchargements par jour" : "");
        }
        catch (Exception e)
        {
            await UiThread.Switch();
            token = null;
            Connected = false;
            Status = "Connexion impossible : " + e.Message;
        }
    }

    /// Enregistre l'identifiant et le mot de passe saisis dans les Réglages, puis se connecte.
    public async Task Save(string user, string password)
    {
        var u = user.Trim();
        Username = u;
        Defaults.Set(UserKey, u);
        if (password.Length > 0) SecretFile.Write(password, PasswordPath);
        token = null;
        Connected = false;
        if (u.Length == 0 || SecretFile.Read(PasswordPath) == null) { Status = "Identifiant et mot de passe nécessaires"; return; }
        var key = AppSettings.Shared.EffectiveOpenSubtitlesKey;
        if (key.Length == 0) { Status = "Il faut aussi une clé API OpenSubtitles"; return; }
        lastAttempt = DateTime.MinValue;
        await Login(new OpenSubtitlesClient(key, UserAgent));
    }

    public void Logout()
    {
        token = null;
        Connected = false;
        Username = "";
        Defaults.Set<string?>(UserKey, null);
        try { File.Delete(PasswordPath); } catch (IOException) { }
        Allowed = null;
        Status = null;
    }

    /// Après un téléchargement ou un refus pour quota.
    public void Note(int? left, DateTimeOffset? reset)
    {
        if (left is { } r) Remaining = r;
        if (reset is { } d) ResetAt = d;
    }

    /// Le jeton a été refusé (expiré) : nouvelle connexion au prochain appel.
    public void TokenRejected()
    {
        token = null;
        Connected = false;
        lastAttempt = DateTime.MinValue;
    }

    /// « Il reste 3 téléchargements OpenSubtitles aujourd'hui », si on le sait.
    public string? RemainingText => Remaining switch
    {
        null => null,
        <= 0 => "Plus de téléchargement OpenSubtitles aujourd'hui",
        var r => $"Il reste {r} téléchargement{(r > 1 ? "s" : "")} OpenSubtitles aujourd'hui",
    };
}
