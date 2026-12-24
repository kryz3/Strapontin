# Strapontin pour Windows

Portage natif de Strapontin pour Windows 10 et 11 (x64), au même niveau que la version Mac. L'interface est en
WinUI 3, le lecteur est libmpv et le moteur de téléchargement est Transmission (ou ton qBittorrent). Les deux versions
partagent le même dépôt et sont maintenues ensemble ; ce dossier ne touche pas à la version Mac.

## Installer

1. Télécharge `Strapontin-Setup-x64.exe` depuis une release `win-v…` de la page [Releases](../../../releases).
2. Lance-le. L'installation se fait pour ton compte seulement, sans droits d'administrateur, dans
   `%LOCALAPPDATA%\Programs\Strapontin`.
3. L'installateur n'est pas signé par un certificat de développeur : Windows SmartScreen peut afficher
   « Windows a protégé votre ordinateur ». Clique sur **Informations complémentaires** › **Exécuter quand même**.

Ensuite, Strapontin se met à jour tout seul. Tu peux aussi lancer la recherche depuis la roue dentée ›
**Rechercher les mises à jour…**, ou dans Réglages › Bibliothèque. Une mise à jour ferme Strapontin quelques
secondes puis le relance. Les téléchargements continuent pendant ce temps.

Tes données (bibliothèque, réglages, cache des fiches, journaux) sont dans `%LOCALAPPDATA%\Strapontin`.
Désinstaller l'app ne les efface pas.

## Configurer

Tout se règle dans les Réglages (Ctrl+,), qui ont les mêmes rubriques que sur Mac. Le premier lancement ouvre un
assistant court ; il se rouvre depuis la roue dentée › **Assistant de démarrage…**.

| Réglage | Rubrique | Par défaut |
|---|---|---|
| Dossiers de la bibliothèque | Bibliothèque | `Vidéos\Films` et `Vidéos\Séries` |
| Clé TMDb, clé OMDb | Fiches | une clé TMDb est fournie avec les versions publiées ; la tienne passe avant |
| Moteur de téléchargement | Téléchargements | intégré (Transmission), ou qBittorrent |
| Indexeur Torznab | Recherche | adresse de l'API, clé, catégories ; aucun indexeur n'est fourni avec l'app |
| TV en streaming | TV et streaming | playlist M3U ou compte Xtream, guide des programmes |

Les identifiants restent sur ce PC, dans ton dossier utilisateur.

## Compiler

Il faut Windows 10 ou 11 x64, le SDK .NET 10 et Inno Setup 6 (seulement pour l'installeur).

```powershell
cd windows
dotnet test tests/Strapontin.Core.Tests
dotnet publish src/Strapontin.App -c Release -r win-x64 -p:Platform=x64 --self-contained -o dist/Strapontin
```

Deux éléments ne sont pas dans le dépôt :

- `libmpv-2.dll`, à copier dans `dist/Strapontin` (build `mpv-dev-x86_64` de shinchiro/mpv-winbuild-cmake) ;
- le moteur intégré, à copier dans `dist/Strapontin/engine` (`transmission-daemon.exe` et ses DLL, tirés du MSI
  officiel de Transmission).

Le workflow `.github/workflows/windows.yml` fait toutes ces étapes. Il sert de référence.

Les clés se passent en variables d'environnement au moment de la compilation : `TMDB_API_KEY`, et pour ta propre
copie `INDEXER_URL` / `INDEXER_API_KEY`, et `DEFAULT_SITES` (noms de définitions Prowlarr séparés par des virgules,
branchés comme sources au premier lancement, dans cet ordre). Elles ne sont jamais versionnées, et une compilation en
CI les ignore. Une copie compilée sans
`STRAPONTIN_FEED_REPOSITORY` ni `STRAPONTIN_UPDATE_PUBLIC_KEY` n'active pas les mises à jour intégrées.

Pour lancer la lecture directement : `Strapontin.exe --play a.mkv b.mkv`. Contrôles sans fenêtre : `--selftest
fichier.mkv`, `--vignettes fichier.mkv [dossier]`, `--analyser ep1.mkv ep2.mkv…`.

## Publier une version

La CI publie une release quand on pousse un tag `win-vX.Y.Z` (les tags `vX.Y.Z` restent ceux du Mac). Elle compile,
crée l'installeur, le signe, puis le publie sans le marquer « latest ». Il ne faut jamais marquer une release
Windows comme « latest » : la version Mac lit ses mises à jour dans la dernière release.

Il faut configurer deux réglages du dépôt une seule fois :

```sh
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out strapontin-win-update.pem
openssl pkey -in strapontin-win-update.pem -pubout -outform DER | base64 | tr -d '\n'; echo   # clé publique
```

- secret `WIN_UPDATE_PRIVATE_KEY` : le contenu de `strapontin-win-update.pem`. Garde aussi ce fichier hors du dépôt.
  Si tu le perds, les copies déjà installées ne pourront plus se mettre à jour toutes seules.
- variable `STRAPONTIN_UPDATE_PUBLIC_KEY` : la ligne base64 affichée par la deuxième commande.

L'app ne lance un installeur téléchargé que si sa signature (ECDSA P-256, SHA-256) correspond à cette clé publique.
Les notes de la release viennent de la section `## X.Y.Z` de `windows/CHANGELOG.md`, si elle existe.
