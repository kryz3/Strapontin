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
