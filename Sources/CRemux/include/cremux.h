// Recoupage d'une vidéo en MPEG-TS pour une télé : la vidéo est recopiée telle quelle, le son recopié ou converti
// (AC3 / AAC) quand la télé ne le lit pas (DTS, TrueHD…). Écrit au fil de l'eau par une fonction de rappel.
#ifndef CREMUX_H
#define CREMUX_H

#include <stdint.h>

typedef struct {
    char container[64];
    char video[32];
    char audio[32];
    int audio_index;      // index (dans le fichier) de la piste son retenue, -1 s'il n'y en a pas
    int audio_channels;
    double duration;      // secondes, 0 si inconnue (direct)
    int width, height;
} cr_info;

typedef enum { CR_AUDIO_COPY = 0, CR_AUDIO_AC3 = 1, CR_AUDIO_AAC = 2, CR_AUDIO_NONE = 3 } cr_audio_mode;

typedef struct {
    const char *url;          // fichier ou adresse http(s)
    const char *headers;      // en-têtes HTTP en plus (« Referer: …\r\n »), peut être NULL
    const char *user_agent;   // peut être NULL
    double start;             // position de départ (s)
    int audio_index;          // -1 : la meilleure piste
    int audio_mode;           // cr_audio_mode
    int live;                 // flux en direct : reconnexion
    int video_mode;           // 0 : image recopiée ; 1 : réencodée en H.264 (puce vidéo du Mac, VideoToolbox)
} cr_options;

// Renvoie 0 si le bloc est parti, < 0 pour tout arrêter (la télé a raccroché).
typedef int (*cr_write_cb)(void *opaque, const uint8_t *buf, int len);

// 0 : ok ; sinon un code négatif, et `err` dit pourquoi (en français).
int cr_probe(const char *url, const char *headers, const char *user_agent, int audio_index,
             cr_info *out, volatile int *cancel, char *err, int errlen);

// Lit jusqu'au bout (ou jusqu'à `*cancel`), en écrivant le MPEG-TS par `cb`. 0 : fin normale.
int cr_remux(const cr_options *o, cr_write_cb cb, void *opaque, volatile int *cancel, char *err, int errlen);

#endif

// Pistes d'un fichier (son et sous-titres), pour les choisir depuis la télécommande.
typedef struct {
    int index;          // index dans le fichier
    int kind;           // 1 son, 2 sous-titres
    char codec[32];
    char language[16];
    char title[96];
    int is_default;
    int channels;
} cr_track;

// Remplit jusqu'à `max` pistes ; renvoie leur nombre (< 0 : erreur, `err` dit pourquoi).
int cr_tracks(const char *url, const char *headers, const char *user_agent, cr_track *out, int max,
              volatile int *cancel, char *err, int errlen);

// Extrait la piste de sous-titres `index` en SRT (texte : SubRip, ASS/SSA convertis). Écrit par `cb`. 0 : ok.
int cr_extract_srt(const char *url, int index, cr_write_cb cb, void *opaque, volatile int *cancel, char *err, int errlen);

// Sous-titres en image (PGS, VobSub, DVB) : chaque image décodée, en niveaux de gris (texte sombre sur fond blanc,
// prête pour la reconnaissance de texte), avec ses temps. `progress` : 0…1000 (position dans le fichier). 0 : ok.
typedef int (*cr_bitmap_cb)(void *opaque, int64_t start_ms, int64_t end_ms, int width, int height, const uint8_t *gray);
int cr_extract_bitmaps(const char *url, int index, cr_bitmap_cb cb, void *opaque, volatile int *progress,
                       volatile int *cancel, char *err, int errlen);

// App web : la vidéo découpée en HLS (fMP4, segments de ~4 s) dans le dossier `dir` (index.m3u8, init.mp4, s00000.m4s…),
// pour le lecteur d'un navigateur (Safari lit le HEVC seulement en fMP4 étiqueté hvc1). Image recopiée ou réencodée
// (`video_mode`), son recopié ou converti (`audio_mode`). Les temps partent de 0 au début de la découpe.
// `pace` est appelé après chaque paquet d'image écrit : `origin` = position dans le fichier du temps 0 de la découpe,
// `written` = secondes déjà découpées. Il peut bloquer (pour ne pas courir trop loin devant le lecteur) ; < 0 : arrêt.
typedef int (*cr_pace_cb)(void *opaque, double origin, double written);
int cr_hls(const cr_options *o, const char *dir, double segment_seconds, cr_pace_cb pace, void *opaque,
           volatile int *cancel, char *err, int errlen);
