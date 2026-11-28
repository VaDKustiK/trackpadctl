#ifndef TRACKPAD_CORE_H
#define TRACKPAD_CORE_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32) && defined(TP_EXPORTS)
#define TP_API __declspec(dllexport)
#else
#define TP_API
#endif

enum {
    TP_USB = 1, TP_BLUETOOTH = 2,
    TP_REPORT_BYTES = 8, TP_MAX_REPORTS = 264, TP_CONTACT_IDS = 16,
    TP_PRIMARY = 1, TP_SECONDARY = 2, TP_MIDDLE = 4,
    TP_BACK = 8, TP_FORWARD = 16
};

enum {
    TP_TAP = 1, TP_SWAP = 2, TP_MIDDLE_ENABLED = 4,
    TP_VERTICAL = 8, TP_HORIZONTAL = 16, TP_INVERT_VERTICAL = 32,
    TP_INVERT_HORIZONTAL = 64, TP_FINE_VERTICAL = 128,
    TP_FINE_HORIZONTAL = 256, TP_DOUBLE_TAP_DRAG = 512
};

typedef struct {
    uint32_t flags;
    uint32_t pointer_percent, wheel_percent;
    uint32_t tap_ms, tap_slop, scroll_slop;
    uint32_t three_finger_button, double_tap_ms, lock_ms;
} tp_settings;

typedef struct {
    int16_t x, y;
    int8_t orientation;
    uint8_t phase, major, minor, size, pressure;
} tp_contact;

typedef struct {
    tp_contact contacts[TP_CONTACT_IDS];
    uint16_t seen, active;
    uint8_t count, physical;
} tp_frame;

typedef struct {
    tp_settings settings;
    tp_frame previous;
    tp_contact tap_origin[TP_CONTACT_IDS];
    uint64_t last_ms, started_ms, primary_tap_ms, lifted_ms;
    int32_t pointer_x, pointer_y, wheel_x, wheel_y, scroll_travel;
    uint8_t transport, mode, buttons, peak_count;
    uint8_t tap_possible, prior_primary_tap, double_tap_candidate, lock_waiting;
} tp_state;

/* The caller owns the state and the output buffer. Callers serialize each device's
 * events. Results are report counts, or -1 for malformed input and -2 for time order. */
TP_API size_t tp_state_size(void);
TP_API int tp_init(tp_state *state, unsigned transport, const tp_settings *settings);
int tp_decode(unsigned transport, const uint8_t *packet, size_t size, tp_frame *frame);
TP_API int tp_is_replay_report(unsigned transport, const uint8_t *packet, size_t size);
TP_API int tp_feed(tp_state *state, uint64_t ms, const uint8_t *packet, size_t size,
                   uint8_t reports[TP_MAX_REPORTS * TP_REPORT_BYTES]);
TP_API int tp_advance(tp_state *state, uint64_t ms, int disconnect,
                      uint8_t reports[TP_MAX_REPORTS * TP_REPORT_BYTES]);

#endif
