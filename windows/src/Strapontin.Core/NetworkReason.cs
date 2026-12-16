using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Strapontin.Core;

/// La vraie cause d'un échec réseau, dite en français (au lieu d'un « injoignable » qui couvre tout). Même texte que sur Mac.
public static class NetworkReason
{
    public static string Describe(Exception error)
    {
        switch (error)
        {
            case TaskCanceledException or TimeoutException: return "pas de réponse à temps";
            case OperationCanceledException: return "requête annulée";
            case HttpRequestException h:
                if (h.InnerException is AuthenticationException) return Tls;
                switch (h.HttpRequestError)
                {
                    case HttpRequestError.NameResolutionError:
                        return "nom de domaine introuvable (le site a changé d'adresse, ou ton FAI / tes DNS le bloquent)";
                    case HttpRequestError.SecureConnectionError: return Tls;
                    case HttpRequestError.ConnectionError:
                        if (h.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData })
                            return "nom de domaine introuvable (le site a changé d'adresse, ou ton FAI / tes DNS le bloquent)";
                        if (h.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut }) return "pas de réponse à temps";
                        if (h.InnerException is SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.NetworkDown })
                            return "pas de connexion Internet";
                        return "connexion refusée par le serveur";
                    case HttpRequestError.ResponseEnded: return "connexion coupée en cours de route";
                    case HttpRequestError.InvalidResponse: return "réponse illisible du serveur";
                    case HttpRequestError.ConfigurationLimitExceeded: return "redirections en boucle";
                }
                return h.Message;
            default: return error.Message;
        }
    }

    const string Tls = "connexion sécurisée (TLS) impossible : certificat invalide, ou connexion interceptée par le FAI";

    /// Sens d'un code HTTP d'erreur, pour l'utilisateur.
    public static string Http(int code) => code switch
    {
        401 => "accès refusé (identifiants demandés)",
        403 => "accès refusé",
        404 => "page introuvable",
        410 => "page supprimée",
        429 => "trop de requêtes, réessaie plus tard",
        >= 500 and < 600 => "le site est en panne de son côté",
        _ => "erreur",
    };
}
