# Changements

Format inspiré de [Keep a Changelog](https://keepachangelog.com/fr/1.1.0/), versions [SemVer](https://semver.org/lang/fr/).
La section d'une version sert de notes à sa release GitHub.

## [Non publié]

## [0.1.10] - 2027-01-02

- **Plein écran du lecteur** : la fenêtre invisible qui sert à lire les sites protégés par Cloudflare ne s'affiche plus
  au milieu de l'écran (page du site visible) quand on passe le lecteur en plein écran ; elle reste hors des écrans,
  quels que soient les espaces, écrans et passages en plein écran.

## [0.1.9] - 2026-12-27

- **Nouveau style « Loge »** : velours, laiton et verre. Barre d'onglets en pilule, titres en italique (Fraunces),
  cadre « À l'affiche » en verre clair (Liquid Glass sur macOS 26), lecteur aux commandes plus lisibles.
- **Lumière d'ambiance** façon Apple TV sur l'Accueil, les Films et les Séries : l'image en vedette, floutée, colore
  toute la page et change avec le carrousel. Le grand visuel se fond dedans au lieu de s'arrêter net.
- **Pour toi** : un petit geste suffit pour passer à la carte suivante (trackpad compris).
- **App web** (Réglages › App web, éteinte par défaut) : n'importe quel navigateur du réseau local (téléphone,
  tablette, ordinateur) appairé par QR code ou code à 6 chiffres parcourt la bibliothèque, lit les vidéos sur
  l'appareil (recoupées en HLS par le Mac au rythme de la lecture, sous-titres WebVTT) et sert de télécommande pour
  le Mac et pour la télé. Rien n'est accessible depuis Internet ; un appareil non appairé ne voit rien.
- **Cast** : sous-titres en image (PGS, VobSub) lus en texte sur le Mac puis envoyés à la télé ; sous-titres en ligne
  proposés d'office quand la vidéo n'a que des sous-titres en image ; aucun ordre réessayé après un arrêt voulu ou
  un nouvel envoi (corrige une vidéo relancée puis coupée sur certaines Samsung).
- **Sources** : une adresse de site qui renvoie vers l'accueil d'un autre domaine en perdant la recherche est
  considérée comme morte, on passe aux adresses suivantes (World-torrent ne renvoyait plus que ses derniers ajouts).

## [0.1.8] - 2026-12-24

- **Regarder sur la télé** (cast DLNA, testé sur des Samsung) : bouton télé dans le lecteur, sur les fiches, les
  épisodes et les chaînes ; télés trouvées toutes seules (recherche relancée à l'ouverture du bouton), allumage des
  Samsung en veille. Fichiers envoyés tels quels quand la télé sait les lire, sinon recoupés par le Mac (son DTS → AC3,
  image réencodée en H.264) ; chaînes en direct relayées sans connexion de plus chez le fournisseur.
- **Télécommande** : lecture, pause, avance, volume, épisode suivant, et ce qui se passe vraiment sur la télé
  (chargement, pause ou arrêt faits sur la télé, autre source) ; sous-titres (ceux de la vidéo, un fichier, ou en
  ligne, décalage Z / X), piste son, liste des épisodes ; ce que la télé ne sait pas faire est dit, pas caché.
  Arrêt propre en quittant, le Mac reste éveillé pendant le cast, accès réseau local bloqué par macOS détecté.
- **En direct** : programmes quel que soit le fournisseur (guide annoncé par la playlist, sinon celui du compte,
  complété par le guide public [XML TV Fr](https://github.com/racacax/XML-TV-Fr), rapproché par nom de chaîne) ;
  « Programmes indisponibles » dit quand il n'y a aucun guide.
- **Ouverture d'une chaîne ou d'un film** affichée tout de suite, et l'échec dit avec sa cause (serveur muet,
  compte refusé…), Réessayer et Chaîne suivante, au lieu de réessais en boucle sans rien dire.
- **Catalogue IPTV** : films et séries chargés en une requête par liste (quelques secondes au lieu de minutes), avec
  un pourcentage ; formulaire de compte qui dit ce qui manque, retours à la ligne collés ignorés, adresse complète
  collée découpée toute seule.
- **Sources plus fiables** : sites protégés ouverts sans outil externe, DNS de secours, vrai nom des fichiers et des
  versions, seuls les sites vérifiés proposés ; erreurs visibles avec leur vraie cause et quoi faire.

## [0.1.7] - 2026-12-13

- **Plusieurs sources de téléchargement** : toutes interrogées ensemble, les autres prennent le relais quand l'une
  est en panne (délai de 25 s par source). L'indexeur d'avant devient la source principale.
- **Sources « site »** : un site public s'ajoute d'après sa définition Prowlarr / Jackett, lue dans l'app (sans
  installer Jackett ni Prowlarr), pages HTML ou API JSON ; liste des sites publics à choisir dans les Réglages.
  Films cherchés aussi par leur titre français.
- **Réglages des sources** en lignes compactes, avec la raison d'une panne sous le nom de la source, et un journal
  des recherches (`~/Library/Logs/Strapontin/recherches.log`) : ce que chaque source a répondu, et en combien de temps.
- **Versions plus claires** : la langue toujours indiquée, avec la source ; vraies pistes audio et sous-titres lues
  dans le début du fichier, alerte si la langue voulue manque ; versions hors préférences à part.
- **Sous-titres en ligne** : on choisit la langue, le meilleur est chargé d'un clic et calé (vitesse et décalage
  réglés tout seuls, calage sur une réplique entendue) ; retenus par film ou série pour l'épisode suivant ; compte
  OpenSubtitles et quota visibles.
- **Fiche de série plus claire** : barre de saison (épisodes vus, « Marquer la saison comme vue », « Télécharger la
  saison »), une seule action par épisode, trait de lecture distinct du téléchargement.
- **Streaming** : la version française d'abord, version anglaise repérable, épisodes cherchés dans toutes les
  versions de la série, « Catalogue en chargement… » plutôt que « Non vérifié ».
- **Lecteur** : notifications empilées, panneau audio et sous-titres sous son bouton, compte à rebours de 10 s en fin
  d'épisode sans générique repéré ; À suivre garde les séries regardées en streaming après une relance.

## [0.1.6] - 2026-11-28

- **Accueil personnalisé** : nouveaux épisodes de tes séries, « Parce que tu as regardé… », « Tes genres »,
  « Avec [acteur] », « Dispo en streaming chez toi », pépites, films de moins de 1 h 40, rangées par genre.
  Sans doublon ni ce que tu as déjà vu ou refusé ; l'ordre change à chaque ouverture.
- **Parcourir par genre** : une page par genre, filtrable (films ou séries, populaires / mieux notés / récents,
  époque, note, dispo en streaming).
- **Pour toi se renouvelle** : nouveau tirage à chaque ouverture, sans remontrer ce que tu viens de voir passer,
  et un bouton « Nouvelles suggestions ».
- **Titres similaires** en bas de chaque fiche, pour aller de fiche en fiche.
- **Mes préférences** (Réglages › Préférences) : langue, qualité, taille maximale d'un film et d'un épisode,
  appliquées partout — téléchargements, Ma liste, ordre des versions en streaming (la langue d'abord : plus de 4K
  VOSTFR devant une VF), audio et sous-titres (en VF, pas de sous-titres sur l'audio français). Tes réglages
  d'avant sont repris.
- **Choix retenus par titre** : la source, la version en streaming, l'audio et les sous-titres, la langue ou la
  qualité choisis pour un film ou une série passent avant tes préférences (toute la série, épisode suivant et Ma
  liste compris). La fiche l'indique, avec « Réinitialiser ».

## [0.1.5] - 2026-11-28

- **Nouvelle organisation, façon Netflix** : onglets Accueil · Pour toi · Films · Séries · Ma liste · En direct.
  L'Accueil commence par « À suivre », puis Pour toi, Ma liste et les tendances ; ta bibliothèque ensuite.
- **Fiche plus simple** : « Lire ▾ » (avec le choix de la source), « + » pour Ma liste, et « ⋯ » pour le reste.
- **Ma liste** : un onglet, et le « + » partout, même sans téléchargements configurés.
- **Versions à télécharger lisibles** : la recommandée en tête, en mots simples (qualité, langue, taille, si ça
  ira vite) ; le nom technique au survol.
- **Lecteur** : vitesse de lecture (0,75× à 2×, touches [ ] =), « Reprise à … · Depuis le début », touche ? pour
  les raccourcis.
- **En direct** : guide des programmes en grille (chaînes × heures), clic pour regarder.
- **Réglages** : l'essentiel visible, le reste dans « Avancé ».
- **Assistant de démarrage** au premier lancement (rouvrable depuis Aide).

## [0.1.4] - 2026-11-26

- **Choisir la source** : le bouton dit ce qui va se passer (« Lire · Fichier », « Reprendre · Streaming ») et
  son menu ▾ propose toutes les sources d'un film ou d'un épisode (fichier téléchargé, versions en streaming).
- **Changer de source en pleine lecture** : colonne « Source » dans Audio et sous-titres ; on reprend au même
  endroit. Le secours quand un fichier bugge.
- **Sous-titres en ligne sans configuration** : « Chercher en ligne… » dans le lecteur fonctionne d'emblée (clé
  OpenSubtitles fournie avec l'app ; la tienne, dans les réglages, passe avant).
- **Son** : l'icône montre l'état réel (coupé, volume) ; curseur toujours visible, molette et ↑ ↓.
- **Mises à jour** : vérifiées discrètement à chaque lancement.
- **Plus clair partout** : des mots simples à la place du jargon, les mêmes étiquettes sur les affiches
  (Téléchargé, Disponible en streaming, Disponible au téléchargement), des écrans vides qui disent quoi faire.

## [0.1.3] - 2026-11-26

**Nouveau**
- **Pour toi** (⌘4) : un fil de programmes choisis d'après tes goûts, à faire défiler, avec affiche, résumé,
  distribution et « Parce que tu as aimé… ». Calculé sur ton Mac.
- **IPTV** : playlists M3U et comptes Xtream. Onglet **En direct** (chaînes par pays et par thème, noms nettoyés,
  qualités regroupées, recherche, favoris, zapping, programme en cours) ; films et séries du fournisseur proposés
  « en streaming » sur la fiche TMDb du titre, avec choix de la version.
- **Un titre, plusieurs sources** : fichier, streaming ou téléchargement ; progression, « vu », Historique et
  « À suivre » sont communs, et l'épisode suivant passe d'une source à l'autre.
- **Sous-titres en ligne** (OpenSubtitles.com) depuis le lecteur, ou un fichier à ajouter.
- Lecteur du direct qui se répare tout seul : reprise au bord du direct, réouverture, qualité plus basse, adresse
  de secours ; pastille « Reconnexion… ».

**Aussi**
- Lecteur : bouton « Épisode précédent » (⇧N), désactivé au premier épisode, qui passe à la saison d'avant si besoin.
- Lecteur : panneau « Épisodes » (E), façon Netflix : toute la saison par-dessus la vidéo, qui continue derrière,
  avec image, titre, durée, résumé, progression et disponibilité de chaque épisode ; un clic lit l'épisode ou lance
  son téléchargement. L'épisode en cours est mis en avant ; Échap ferme le panneau.
- Barre du haut toujours visible, sur toutes les pages, fiches comprises.
- Recherche par acteur : acteurs et équipe dans la recherche, page de chaque personne (photo, biographie,
  filmographie), distribution cliquable sur les fiches.
- Langues audio et sous-titres retenues par série, d'une séance à l'autre.
- Qualité des téléchargements (Réglages › Téléchargements) : 720p, 1080p, 4K si disponible ou la meilleure, taille
  maximale par épisode ; une série commencée garde la qualité de ses épisodes ; qualité propre à chaque série suivie.
- Notification quand un téléchargement est terminé (un clic ouvre la fiche).
- Mini-lecteur (⇧P) : petite fenêtre toujours devant, dans un coin de l'écran.
- Touches multimédia, Centre de contrôle et écran verrouillé : lecture/pause, ±10 s, épisode suivant/précédent.
- Historique (⌘Y) : ce qui a été regardé, par jour, avec reprise et « marquer comme non vu ».

**Amélioré**
- Contrôle du son façon QuickTime : icône qui suit l'état réel (coupé, volume), curseur toujours visible.
- Dégradé du lecteur sur toute la fenêtre ; images et noms des titres toujours tirés de TMDb.

## [0.1.2] - 2026-11-23

- Images de la bibliothèque de retour (Accueil, Films, Séries, fiches) : les affiches et fonds restés dans le cache de
  l'ancienne app sont repris, et tout visuel absent du disque est retéléchargé au lancement.
- Barre du haut : capsule en verre avec une ombre douce, plus de bande floue qui apparaît en faisant défiler ;
  elle s'efface et revient en douceur. Le champ de la page Recherche reste en haut.
- Réglages : roue dentée discrète dans la capsule (⌘,) ; nouveau menu Aller (⌘1 à ⌘4, Stockage, Indexeur).
- Une copie compilée sur sa machine reçoit aussi les mises à jour.

## [0.1.1] - 2026-11-23

- Navigation façon Apple TV : barre d'onglets translucide qui flotte sur les images et s'efface en défilant ;
  la barre latérale disparaît. Une page Recherche avec le seul champ de l'app (loupe ou ⌘F).
- Recherche : sections Bibliothèque, Films et Séries affichées tout de suite, chacune remplie dès que sa réponse
  arrive (squelettes d'affiches pendant l'attente), « Aucun résultat » ou erreur par section ; pastilles de l'indexeur
  chargées ensuite, sans bloquer les affiches.
- Plus rapide : réponses TMDb et images en cache (mémoire et disque), une seule connexion réutilisée, identification
  de la bibliothèque en parallèle, fiche préchargée au survol d'une affiche.
- Interface optimiste : lancer, mettre en pause, reprendre ou annuler un téléchargement, supprimer un titre, corriger
  une fiche se voit immédiatement, avec retour en arrière et message discret si l'action échoue.
- Nouvelle icône : un fauteuil de cinéma rouge.
- README.env.md : obtenir une clé TMDb et brancher un indexeur pas à pas.

## [0.1.0] - 2026-11-23

Première version publique. Strapontin s'appelait « Lecteur » : ses données et réglages sont repris au premier
lancement.

- Lecture libmpv sans perte : décodage matériel fiable, rendu `gpu-next`, pistes audio et sous-titres,
  passthrough, reprise de lecture.
- Bibliothèque surveillée, noms de release reconnus, fiches TMDb (et note IMDb via OMDb).
- Interface façon Apple TV, ambiance salle de cinéma : barre latérale repliable, recherche unique en haut
  de la fenêtre, accueil, films, séries, fiches immersives, Découvrir.
- Séries épisode par épisode, une fiche par épisode.
- Épisode suivant au générique sans couper une scène finale, « Passer l'intro / le récap » (chapitres ou
  empreinte audio), vignettes sur la barre de temps.
- Téléchargements : moteur intégré (Transmission) ou qBittorrent, progression sur l'affiche, indexeur Torznab
  générique avec suivi automatique.
- Mises à jour intégrées (Sparkle 2, signature EdDSA).
