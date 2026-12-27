<p align="center"><img src="docs/images/icone.png" alt="" width="128"></p>

# Strapontin

**Ta vidéothèque sur Mac, façon Apple TV, lue sans perte.**

Strapontin est une app macOS native (SwiftUI) pour regarder tes films et séries. La vidéo est décodée par
[libmpv](https://mpv.io), directement depuis le fichier : pas de serveur, pas de transcodage, pas de recompression.
Les fiches (affiches, résumés, distribution, épisodes) viennent de [TMDb](https://www.themoviedb.org).

*[English version](README.md).*

![Accueil](docs/images/accueil.jpg)

| Films | Fiche |
|---|---|
| ![Films](docs/images/films.jpg) | ![Fiche d'un film](docs/images/fiche.jpg) |

| Série | Recherche |
|---|---|
| ![Fiche d'une série](docs/images/serie.jpg) | ![Recherche](docs/images/recherche.jpg) |

<sub>Captures faites avec une bibliothèque de démonstration : les films libres de la
[Blender Foundation](https://studio.blender.org/films/) et la série libre *Pioneer One*.</sub>

## Fonctionnalités

**Bibliothèque**
- Surveille `~/Documents/Films` et `~/Documents/Séries` (et les dossiers que tu ajoutes) : un fichier déposé
  apparaît en quelques secondes.
- Reconnaît les noms de release (`Film.2019.2160p.REMUX.HDR…`, `Série/Saison 2/Série.S02E03…`) et va chercher la
  fiche TMDb : affiche, fond, logo du titre, résumé, genres, durée, note, lien IMDb (note IMDb via OMDb, en option).
- Fiche erronée : « Corriger la fiche », et la page suit la nouvelle fiche.

**Interface**
- Navigation façon Apple TV : une barre d'onglets translucide qui flotte sur les images (Accueil, Pour toi, Films,
  Séries, Ma liste, En direct, téléchargements en cours). Un assistant guide le premier lancement. Une seule recherche (loupe ou ⌘F) : ta
  bibliothèque et tout le catalogue TMDb, section par section.
- Tout réagit tout de suite : un téléchargement lancé apparaît aussitôt, une pause, une suppression ou une fiche
  corrigée se voient avant même la réponse du moteur ou du réseau (et reviennent en arrière si ça échoue).
- Grand visuel plein cadre qui défile avec le logo du titre ; rangées « À suivre » (avec progression),
  « Ajoutés récemment », par genre ; fiches immersives, distribution, informations.
- Séries épisode par épisode : image, date, durée et résumé de chaque épisode, une fiche par épisode avec
  précédent / suivant.
- Accueil façon Netflix et personnalisé : « À suivre », Pour toi, nouveaux épisodes de tes séries, « Parce que tu
  as regardé… », tes genres, « Avec [acteur] », dispo en streaming, pépites, films courts, rangées par genre et
  « Parcourir par genre » (page filtrable : films ou séries, tri, époque, note, streaming). L'ordre change à chaque
  ouverture. Fiche simple : « Lire ▾ » (choix de la source), « + » Ma liste, « ⋯ », et « Titres similaires » pour
  aller de fiche en fiche.
- **Pour toi** (⌘4) : un fil de programmes choisis d'après tes goûts (bibliothèque, ce que tu regardes, Ma liste,
  réactions), calculé sur ton Mac ; un nouveau tirage à chaque ouverture et « Nouvelles suggestions ».
- **Mes préférences** (langue VF / VOSTFR / VO, qualité, tailles maximales) valent partout : téléchargements, Ma
  liste, ordre des versions en streaming, audio et sous-titres. Ce que tu choisis pour un film ou une série (source,
  version, pistes, langue, qualité) est retenu pour lui, épisodes suivants compris. **Historique** (⌘Y), **Ma liste**, recherche par acteur.

**Un titre, plusieurs sources**
- Un film ou un épisode peut se lire depuis un fichier de la bibliothèque, en streaming ou après téléchargement :
  « Lire · Fichier ▾ » prend la meilleure source, le menu propose les autres, et la colonne « Source » du lecteur
  permet d'en changer en pleine lecture, au même endroit.
- Progression, « vu », Historique et « À suivre » sont ceux du titre, quelle que soit la source : on reprend un
  épisode en streaming là où on l'avait laissé en fichier, et l'épisode suivant peut venir d'une autre source.

**IPTV** (facultatif)
- Playlists M3U / M3U8 (adresse ou fichier) et comptes **Xtream** (serveur, identifiant, mot de passe), gardés sur
  ce Mac. Chargement progressif : les chaînes d'abord, l'index des films et séries ensuite, en fond.
- **Regarder sur la télé** (cast DLNA, testé sur des Samsung) : télés trouvées toutes seules, fichiers envoyés tels
  quels ou recoupés par le Mac quand la télé ne sait pas les lire (DTS → AC3, H.264), chaînes relayées ; télécommande
  avec lecture/pause/avance/volume, épisode suivant, sous-titres (intégrés, fichier ou en ligne), piste son et épisodes.
- **App web** (facultative, éteinte par défaut) : tout navigateur du réseau local (téléphone, tablette, ordinateur),
  appairé par QR code ou code à 6 chiffres, parcourt la bibliothèque, lit sur l'appareil (HLS recoupé par le Mac au
  fil de la lecture, sous-titres WebVTT) et sert de télécommande au Mac et à la télé. Rien n'est joignable depuis Internet.
- **En direct** : chaînes rangées par pays et par thème, noms nettoyés (« FR| CANAL+ SPORT ᴴᴰ » → Canal+ Sport),
  variantes HD / Full HD / 4K regroupées avec choix de la qualité, recherche tolérante, favoris, zapping ↑ ↓,
  programme en cours et guide en grille ; lecteur qui se répare tout seul quand le flux fige ou coupe.
- Films et séries du fournisseur : « Regarder en streaming » sur la fiche TMDb du titre, choix de la version (VF,
  VOSTFR, 4K…).

**Lecture**
- libmpv, décodage matériel VideoToolbox quand il est fiable (`auto-safe`), sinon logiciel : c'est l'image du
  fichier. Rendu `gpu-next` (Vulkan / MoltenVK), profil `high-quality`, mise à l'échelle `ewa_lanczossharp`.
- Pistes audio et sous-titres (les `.srt` à côté du fichier sont chargés), passthrough vers un ampli
  (TrueHD/Atmos, DTS-HD), reprise là où tu t'étais arrêté.
- **Sous-titres en ligne** (OpenSubtitles.com) : le meilleur dans la langue choisie, en un clic depuis le lecteur,
  sans rien configurer, calé tout seul (vitesse, décalage) et retenu pour l'épisode suivant ; ou un fichier `.srt`.
- **Épisode suivant** dès le générique de fin, sans jamais couper une scène après le générique.
- **Passer l'intro / le récap** : chapitres du fichier, sinon comparaison du son des épisodes d'une même saison,
  calculée sur ton Mac.
- **Vignettes** au survol de la barre de temps (HDR et Dolby Vision compris).
- Vitesse de lecture, « Reprise à … / Depuis le début », touche ? pour tous les raccourcis.

**Téléchargements** (facultatif)
- Moteur intégré (Transmission, sans fenêtre) ou qBittorrent. Un `.torrent` ou un lien magnet glissé sur la
  fenêtre est rattaché à sa fiche ; la progression s'affiche directement sur l'affiche.
- Recherche sur **plusieurs sources à la fois** : indexeurs Torznab de ton choix (Jackett, Prowlarr ou un indexeur
  qui expose l'API) et sites publics ajoutés d'après leur définition Prowlarr / Jackett, lue dans l'app (sans
  installer Jackett ni Prowlarr). Si une source est en panne, les autres prennent le relais ; un journal dit ce que
  chacune a répondu. Versions classées sur la fiche (langue et pistes indiquées), téléchargement d'un épisode,
  d'une saison ou des épisodes manquants, suivi automatique des films et séries.

**Mises à jour** intégrées (Sparkle 2) : chaque version est vérifiée par une signature EdDSA avant d'être installée.

> Strapontin ne fournit aucun contenu. Télécharge seulement ce que tu as le droit de télécharger.

## Installer

1. Télécharge `Strapontin-x.y.z.dmg` depuis la page [Releases](../../releases/latest).
2. Ouvre-le et glisse **Strapontin** sur **Applications**.
3. L'app n'est pas signée par un compte développeur Apple : au premier lancement, clic droit sur Strapontin ›
   **Ouvrir** › Ouvrir (ou `xattr -dr com.apple.quarantine /Applications/Strapontin.app`).
4. Accepte l'accès au dossier Documents : c'est là que sont tes vidéos.

Ensuite, Strapontin se met à jour tout seul (menu Strapontin › Rechercher les mises à jour…).

Configuration requise : Mac Apple Silicon, macOS 14 ou plus.

## Configurer

Toutes les clés se saisissent dans les Réglages, ou dans un fichier `.env` si tu compiles ta copie : voir
**[README.env.md](README.env.md)** pour obtenir une clé TMDb et brancher un indexeur pas à pas.

| Réglage | Où | |
|---|---|---|
| Langue, qualité, tailles maximales | Réglages › Préférences | VF, 1080p, 4 Go par film, 2 Go par épisode par défaut ; chaque titre peut avoir les siens (⋯ de sa fiche) |
| Dossiers de la bibliothèque | Réglages › Bibliothèque | `~/Documents/Films` et `~/Documents/Séries` par défaut |
| Clé TMDb | Réglages › Fiches | fournie avec les versions publiées ; la tienne passe avant ([clé gratuite](https://www.themoviedb.org/settings/api)) |
| Clé OMDb | Réglages › Fiches | facultative, pour la note IMDb |
| Moteur de téléchargement | Réglages › Téléchargements | intégré, ou qBittorrent |
| Sources (indexeurs, sites) | Réglages › Indexeur | plusieurs sources dans l'ordre de secours : indexeur Torznab (adresse de l'API, clé, catégories) ou site public (« Ajouter un site public… ») ; ou `INDEXER_URL` / `INDEXER_API_KEY` dans `.env` pour ta propre copie |
| Mises à jour | Réglages › Bibliothèque, ou menu Strapontin | recherche automatique, ou à la demande |

Les clés restent sur ton Mac (la clé de l'indexeur dans un fichier lisible par toi seul).

## Compiler

```sh
brew install mpv dylibbundler pkg-config transmission-cli molten-vk
cp .env.example .env        # puis renseigne-le (voir README.env.md)
swift test
./scripts/bundle.sh         # build/Strapontin.app, build/Strapontin.dmg, build/Strapontin.zip
```

Pour développer : `TMDB_API_KEY=… swift run Strapontin`.

`.env` n'est jamais versionné. `scripts/bundle.sh` le lit sans l'exécuter et place la clé TMDb dans
l'Info.plist de l'app ; sans clé, chacun saisit la sienne dans les réglages. Une copie compilée sans adresse
d'appcast n'active pas les mises à jour intégrées.

## Organisation du code

```
Sources/
  StrapontinCore/        logique pure, testée : noms de release, TMDb, Torznab, Transmission / qBittorrent,
                      épisodes, choix des versions, intro et générique (empreinte audio), épisode suivant
  Strapontin/            l'app SwiftUI
    Views/            accueil, films, séries, fiches, réglages
    Player/           lecteur libmpv, commandes, vignettes, détection d'intro
    Tracker/          moteur de téléchargement, indexeur, Découvrir
  Cmpv/               module système pour libmpv (Homebrew)
Tests/StrapontinCoreTests
scripts/              bundle.sh (app, dmg, zip), appcast.sh (mises à jour)
.github/workflows/    build.yml (tests et build), release.yml (release sur tag)
docs/                 architecture, publication d'une version, captures
```

Plus de détails dans [docs/architecture.md](docs/architecture.md).

## Raccourcis pendant la lecture

| Touche | Action |
|---|---|
| Espace, clic | pause / lecture |
| ← → | −5 s / +5 s (avec ⇧ : 1 min) |
| ↑ ↓ | volume |
| F, double-clic | plein écran |
| A / S | piste audio / sous-titres suivants |
| Entrée | passer l'intro ou le récap |
| N | épisode suivant |
| I | infos techniques |
| Échap | quitter le plein écran, puis fermer |

## Contribuer

Voir [CONTRIBUTING.md](CONTRIBUTING.md) ; l'historique des versions est dans [CHANGELOG.md](CHANGELOG.md).

## Licence

[GPL-3.0](LICENSE). Strapontin embarque libmpv et FFmpeg ainsi que Transmission, distribués sous GPL : l'app qui les
contient doit l'être sous une licence compatible.

## Crédits

- [mpv / libmpv](https://mpv.io) et [FFmpeg](https://ffmpeg.org) : lecture et décodage.
- [libplacebo](https://code.videolan.org/videolan/libplacebo) et [MoltenVK](https://github.com/KhronosGroup/MoltenVK) : rendu.
- [Transmission](https://transmissionbt.com) : moteur de téléchargement intégré.
- [Sparkle](https://sparkle-project.org) : mises à jour (licence MIT).
- [hls.js](https://github.com/video-dev/hls.js) (Apache-2.0) : lecture dans l'app web hors Safari.
- [Fraunces](https://github.com/undercasetype/Fraunces) (SIL Open Font License) : titres en italique.
- [TMDb](https://www.themoviedb.org) : fiches, affiches et images.
  *This product uses TMDB and the TMDB APIs but is not endorsed, certified, or otherwise approved by TMDB.*
