// Rozhraní RDP knihovny pro Swift a C#. Popis chování je v rdp/core/src/lib.rs.
#ifndef REMOTE_RDP_H
#define REMOTE_RDP_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

typedef struct RdpSession RdpSession;

// Proč relace skončila.
enum {
    RDP_CLOSED_LOCALLY = 0,
    RDP_CLOSED_BY_SERVER = 1,
    RDP_CONNECTION_LOST = 2,
    RDP_WRONG_CREDENTIALS = 3,
    RDP_ACCOUNT_REFUSED = 4,
    RDP_NLA_UNAVAILABLE = 5,
    RDP_CERTIFICATE_REFUSED = 6,
    RDP_TIMED_OUT = 7,
    RDP_UNREACHABLE = 8,
    RDP_FAILED = 9,
};

// Jak se přenáší obraz. Neznámá hodnota je totéž jako RDP_GRAPHICS_CLASSIC.
enum {
    RDP_GRAPHICS_CLASSIC = 0,
    // Grafický kanál s kodeky, které H.264 nepotřebují.
    RDP_GRAPHICS_PIPELINE = 1,
    // Grafický kanál s H.264. Když ho zařízení neumí, je to totéž jako RDP_GRAPHICS_PIPELINE.
    RDP_GRAPHICS_H264 = 2,
};

// Čím přišla poslední změna obrazu. Server může v grafickém kanálu kodeky podle obsahu střídat.
enum {
    RDP_ENCODING_UNKNOWN = 0,   // ještě žádný obraz
    RDP_ENCODING_CLASSIC = 1,
    RDP_ENCODING_PIPELINE = 2,  // grafický kanál bez H.264
    RDP_ENCODING_H264 = 3,
};

// Stav sdílené složky.
enum {
    RDP_FOLDER_NONE = 0,    // nesdílí se, nebo o ní server ještě nerozhodl
    RDP_FOLDER_SHARED = 1,
    RDP_FOLDER_FAILED = 2,  // složka nejde otevřít, nebo ji server odmítl; relace běží bez ní
};

// Nové položky přibývají jen na konec a nula v nich znamená dosavadní chování.
typedef struct {
    const char *host;
    uint16_t port;
    const char *username;
    const char *domain;  // může být NULL
    const char *password;
    uint16_t width;
    uint16_t height;
    uint32_t scale_percent;
    uint32_t keyboard_layout;
    bool clipboard;
    uint32_t graphics;          // RDP_GRAPHICS_*
    // Úplná cesta ke složce, kterou Windows uvidí jako disk RemoteApps; NULL nebo prázdná nesdílí nic.
    // Aplikace k ní musí mít přístup až do volání closed.
    const char *shared_folder;
} RdpOptions;

// Měření od začátku relace. Nové spojení začíná od nuly.
typedef struct {
    uint64_t received_bytes;  // všechno přijaté ze sítě, i se šifrováním a daty schránky a disku
    uint64_t frames;          // kolikrát present vrátilo true
    uint32_t encoding;        // RDP_ENCODING_*
    uint32_t folder;          // RDP_FOLDER_*
} RdpStatistics;

// Všechna volání přicházejí z vlákna relace, nikdy dvě najednou. Ukazatele platí jen během volání.
typedef struct {
    void *context;
    // Certifikát, který neprošel běžným ověřením. Musí odpovědět hned; heslo ještě neodešlo.
    bool (*certificate)(void *context, const uint8_t *der, size_t length);
    void (*connected)(void *context, bool kerberos);
    void (*desktop_size)(void *context, uint16_t width, uint16_t height);
    // Změněný výřez plochy, pixely 0x00RRGGBB po řádcích bez mezer.
    void (*update)(void *context, const uint32_t *pixels, uint16_t width, uint16_t height, uint16_t left, uint16_t top, uint16_t columns, uint16_t rows);
    // Dávka změn je celá. Vrátí false, když teď nejde zobrazit; knihovna to za chvíli zkusí znovu.
    bool (*present)(void *context);
    // RGBA bez předem vynásobené průhlednosti.
    void (*pointer_image)(void *context, const uint8_t *rgba, size_t length, uint16_t width, uint16_t height, uint16_t hotspot_x, uint16_t hotspot_y);
    void (*pointer_visible)(void *context, bool visible);
    void (*pointer_position)(void *context, uint16_t x, uint16_t y);
    // Schránka Windows se změnila. has_text je false, když v ní není text nebo je důvěrný.
    void (*clipboard_offer)(void *context, bool has_text);
    // Odpověď na rdp_request_clipboard, vždy v pořadí žádostí; NULL, když text nepřišel.
    void (*clipboard_text)(void *context, const uint8_t *utf8, size_t length);
    // Poslední volání. Potom se context už nepoužije.
    void (*closed)(void *context, int32_t reason, const uint8_t *detail, size_t length);
} RdpCallbacks;

// Spustí relaci. NULL znamená neplatné volby a žádné volání nepřijde.
RdpSession *rdp_start(const RdpOptions *options, RdpCallbacks callbacks);
// Požádá o ukončení a uvolní session. Volání closed přijde i potom.
void rdp_close(RdpSession *session);

void rdp_key(const RdpSession *session, uint8_t scancode, bool extended, bool down);
// Stisk i puštění klávesy Pause, která nemá vlastní kód. Ctrl+Pause je obyčejná rozšířená klávesa 0x46.
void rdp_pause(const RdpSession *session);
void rdp_unicode(const RdpSession *session, uint16_t unit, bool down);
// Zámky klávesnice. Windows při tom pustí všechny klávesy, držené je proto potřeba stisknout znovu.
void rdp_sync_locks(const RdpSession *session, bool scroll, bool num, bool caps);
void rdp_mouse(const RdpSession *session, uint16_t flags, int16_t wheel, uint16_t x, uint16_t y);
void rdp_mouse_extra(const RdpSession *session, uint16_t flags, uint16_t x, uint16_t y);
void rdp_resize(const RdpSession *session, uint16_t width, uint16_t height, uint32_t scale_percent);
// Text zdejší schránky v UTF-8.
void rdp_offer_clipboard(const RdpSession *session, const uint8_t *utf8, size_t length);
void rdp_request_clipboard(const RdpSession *session);

// Levné čtení z kteréhokoli vlákna, dokud se nezavolá rdp_close. Pro NULL vyplní nuly.
void rdp_statistics(const RdpSession *session, RdpStatistics *statistics);
// Jestli systém umí H.264. Zjišťuje se při prvním volání a může to trvat i sekundy, proto nevolat z hlavního vlákna.
bool rdp_h264_available(void);

#endif
