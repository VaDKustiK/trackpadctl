#include "trackpad.h"

enum { PENDING, SCROLLING, DRAGGING, CONSUMED };

typedef struct {
    uint8_t *bytes;
    int count;
} output;

static int signed_13(unsigned value)
{
    value &= 0x1fff;
    return (value & 0x1000) ? (int)value - 0x2000 : (int)value;
}

int tp_decode(unsigned transport, const uint8_t *packet, size_t size, tp_frame *frame)
{
    size_t prefix;
    unsigned report_id;
    switch (transport) {
    case TP_USB: prefix = 12; report_id = 0x02; break;
    case TP_BLUETOOTH: prefix = 4; report_id = 0x31; break;
    default: return 0;
    }

    if (size < prefix || size > prefix + 15 * 9 || (size - prefix) % 9 != 0 ||
        packet[0] != report_id)
        return 0;

    *frame = (tp_frame){0};
    frame->physical = packet[1] & 1;
    for (size_t offset = prefix; offset < size; offset += 9) {
        const uint8_t *record = packet + offset;
        unsigned id = record[8] & 15;
        uint16_t bit = (uint16_t)(1u << id);
        if (frame->seen & bit)
            return 0;

        tp_contact *contact = &frame->contacts[id];
        unsigned packed = (unsigned)record[0] | ((unsigned)record[1] << 8) |
                          ((unsigned)record[2] << 16) | ((unsigned)record[3] << 24);
        contact->x = (int16_t)signed_13(packed);
        contact->y = (int16_t)-signed_13(packed >> 13);
        contact->phase = record[3] >> 6;
        contact->major = record[4];
        contact->minor = record[5];
        contact->size = record[6];
        contact->pressure = record[7];
        contact->orientation = (int8_t)((int)(record[8] >> 5) - 4);
        frame->seen |= bit;
        if (contact->phase == 2) {
            frame->active |= bit;
            ++frame->count;
        }
    }
    return 1;
}

TP_API int tp_is_replay_report(unsigned transport, const uint8_t *packet, size_t size)
{
    tp_frame frame;
    return tp_decode(transport, packet, size, &frame);
}

static int bounded(int value, int limit)
{
    if (value > limit)
        return limit;
    if (value < -limit)
        return -limit;
    return value;
}

static void emit(output *out, unsigned buttons, int x, int y, int vertical, int horizontal)
{
    do {
        int dx = bounded(x, 127), dy = bounded(y, 127);
        int v = bounded(vertical, 32767), h = bounded(horizontal, 32767);
        uint8_t *report = out->bytes + out->count * TP_REPORT_BYTES;
        report[0] = 2;
        report[1] = (uint8_t)buttons;
        report[2] = (uint8_t)dx;
        report[3] = (uint8_t)dy;
        report[4] = (uint8_t)v;
        report[5] = (uint8_t)((uint16_t)v >> 8);
        report[6] = (uint8_t)h;
        report[7] = (uint8_t)((uint16_t)h >> 8);
        ++out->count;
        x -= dx;
        y -= dy;
        vertical -= v;
        horizontal -= h;
    } while (x || y || vertical || horizontal);
}

static void buttons(tp_state *state, output *out, uint8_t value)
{
    if (state->buttons != value) {
        state->buttons = value;
        emit(out, value, 0, 0, 0, 0);
    }
}

static uint8_t click_button(const tp_state *state, unsigned count)
{
    int swap = (state->settings.flags & TP_SWAP) != 0;
    if (count == 3 && (state->settings.flags & TP_MIDDLE_ENABLED))
        return TP_MIDDLE;
    if (count == 2)
        return swap ? TP_PRIMARY : TP_SECONDARY;
    return swap ? TP_SECONDARY : TP_PRIMARY;
}

static int magnitude(int value)
{
    return value < 0 ? -value : value;
}

static void deltas(const tp_frame *previous, const tp_frame *frame, int *x, int *y)
{
    *x = 0;
    *y = 0;
    if (frame->count == 0 || frame->active != previous->active)
        return;

    /* Compute a centroid delta only while contact identity is stable. */
    for (unsigned id = 0; id < TP_CONTACT_IDS; ++id) {
        if (frame->active & (1u << id)) {
            *x += frame->contacts[id].x - previous->contacts[id].x;
            *y += frame->contacts[id].y - previous->contacts[id].y;
        }
    }
}

static int scaled(int delta, uint32_t percent, int divisor, int32_t *remainder)
{
    int numerator = delta * (int)percent + *remainder;
    *remainder = numerator % divisor;
    return numerator / divisor;
}

static void motion(tp_state *state, output *out, int dx, int dy, unsigned count)
{
    int x = scaled(dx, state->settings.pointer_percent, (int)count * 100, &state->pointer_x);
    int y = scaled(dy, state->settings.pointer_percent, (int)count * 100, &state->pointer_y);
    if (x || y)
        emit(out, state->buttons, x, y, 0, 0);
}

static void scroll(tp_state *state, output *out, int dx, int dy)
{
    uint32_t flags = state->settings.flags;
    int v = 0, h = 0;
    /* The delta is a sum over two contacts. One fine unit per two sensor
     * units at 100% gain. Without a multiplier, send raw detent counts. */
    if (flags & TP_VERTICAL) {
        int divisor = (flags & TP_FINE_VERTICAL) ? 400 : 48000;
        v = scaled((flags & TP_INVERT_VERTICAL) ? dy : -dy,
                   state->settings.wheel_percent, divisor, &state->wheel_y);
    }
    if (flags & TP_HORIZONTAL) {
        int divisor = (flags & TP_FINE_HORIZONTAL) ? 400 : 48000;
        h = scaled((flags & TP_INVERT_HORIZONTAL) ? -dx : dx,
                   state->settings.wheel_percent, divisor, &state->wheel_x);
    }
    if (v || h)
        emit(out, state->buttons, 0, 0, v, h);
}

static void expire_lock(tp_state *state, output *out, uint64_t ms)
{
    if (state->lock_waiting && ms - state->lifted_ms >= state->settings.lock_ms) {
        buttons(state, out, 0);
        state->lock_waiting = 0;
        state->mode = CONSUMED;
    }
}

static void begin_sequence(tp_state *state, uint64_t ms, unsigned count)
{
    state->started_ms = ms;
    state->peak_count = 0;
    state->tap_possible = 1;
    state->double_tap_candidate = (uint8_t)(count == 1 && state->prior_primary_tap &&
        (state->settings.flags & TP_DOUBLE_TAP_DRAG) &&
        ms - state->primary_tap_ms <= state->settings.double_tap_ms);
    state->prior_primary_tap = 0;
    state->wheel_x = state->wheel_y = state->scroll_travel = 0;
    state->mode = state->lock_waiting ? DRAGGING : PENDING;
    state->lock_waiting = 0;
}

static void track_tap(tp_state *state, const tp_frame *frame)
{
    if (frame->count > state->peak_count)
        state->peak_count = frame->count;
    if (frame->count > 1)
        state->double_tap_candidate = 0;
    if (!state->tap_possible)
        return;

    for (unsigned id = 0; id < TP_CONTACT_IDS; ++id) {
        unsigned bit = 1u << id;
        if (!(frame->active & bit))
            continue;
        const tp_contact *contact = &frame->contacts[id];
        tp_contact *origin = &state->tap_origin[id];
        if (!(state->previous.active & bit))
            *origin = *contact;
        if ((uint32_t)(magnitude(contact->x - origin->x) + magnitude(contact->y - origin->y)) >
            state->settings.tap_slop)
            state->tap_possible = 0;
    }
}

static void lift(tp_state *state, output *out, uint64_t ms)
{
    if (state->mode == DRAGGING) {
        if (state->settings.lock_ms != 0) {
            state->lock_waiting = 1;
            state->lifted_ms = ms;
        } else {
            buttons(state, out, 0);
        }
    } else if (state->mode == PENDING && state->peak_count <= 3 && state->tap_possible &&
               (state->peak_count != 3 || (state->settings.flags & TP_MIDDLE_ENABLED)) &&
               (state->settings.flags & TP_TAP) && ms - state->started_ms <= state->settings.tap_ms) {
        buttons(state, out, click_button(state, state->peak_count));
        buttons(state, out, 0);
        state->prior_primary_tap = state->peak_count == 1;
        state->primary_tap_ms = ms;
    }
    state->mode = CONSUMED;
}

static void gesture(tp_state *state, output *out, uint64_t ms, const tp_frame *frame, int dx, int dy)
{
    if (!frame->count) {
        if (state->previous.count)
            lift(state, out, ms);
        return;
    }
    if (!state->previous.count)
        begin_sequence(state, ms, frame->count);
    track_tap(state, frame);

    if (state->mode == PENDING) {
        if (frame->count == 3 && state->settings.three_finger_button) {
            state->mode = DRAGGING;
            buttons(state, out, (uint8_t)state->settings.three_finger_button);
        } else if (state->double_tap_candidate && !state->tap_possible &&
                   ms - state->started_ms <= state->settings.tap_ms) {
            state->mode = DRAGGING;
            buttons(state, out, click_button(state, 1));
        } else if (frame->count == 2) {
            uint32_t flags = state->settings.flags;
            int travel = ((flags & TP_HORIZONTAL) ? magnitude(dx) : 0) +
                         ((flags & TP_VERTICAL) ? magnitude(dy) : 0);
            state->scroll_travel += travel;
            if (travel && (uint32_t)state->scroll_travel >= state->settings.scroll_slop * 2u)
                state->mode = SCROLLING;
        }
    }

    if (state->mode == SCROLLING && frame->count == 2)
        scroll(state, out, dx, dy);
    else if (state->mode == DRAGGING || (state->mode == PENDING && state->peak_count == 1 &&
                                        (!state->double_tap_candidate || !state->tap_possible)))
        motion(state, out, dx, dy, frame->count);
}

TP_API size_t tp_state_size(void)
{
    return sizeof(tp_state);
}

TP_API int tp_init(tp_state *state, unsigned transport, const tp_settings *settings)
{
    if ((transport != TP_USB && transport != TP_BLUETOOTH) || (settings->flags & ~1023u) ||
        settings->pointer_percent < 25 || settings->pointer_percent > 400 ||
        settings->wheel_percent < 25 || settings->wheel_percent > 400 ||
        settings->tap_ms < 1 || settings->tap_ms > 1000 || settings->tap_slop > 1000 ||
        settings->scroll_slop > 1000 || settings->three_finger_button > TP_MIDDLE ||
        settings->double_tap_ms < 1 || settings->double_tap_ms > 1000 || settings->lock_ms > 5000)
        return 0;
    *state = (tp_state){0};
    state->settings = *settings;
    state->transport = (uint8_t)transport;
    return 1;
}

TP_API int tp_feed(tp_state *state, uint64_t ms, const uint8_t *packet, size_t size,
                   uint8_t reports[TP_MAX_REPORTS * TP_REPORT_BYTES])
{
    tp_frame frame;
    if (ms < state->last_ms)
        return -2;
    if (!tp_decode(state->transport, packet, size, &frame))
        return -1;
    output out = {reports, 0};
    expire_lock(state, &out, ms);

    int dx, dy;
    deltas(&state->previous, &frame, &dx, &dy);
    if (frame.active != state->previous.active) {
        state->pointer_x = state->pointer_y = 0;
        state->scroll_travel = 0;
    }

    if (frame.physical || state->previous.physical) {
        state->lock_waiting = state->prior_primary_tap = 0;
        state->mode = CONSUMED;
        if (frame.physical && !state->previous.physical) {
            uint8_t value = click_button(state, frame.count);
            if (state->buttons != value)
                buttons(state, &out, 0);
            buttons(state, &out, value);
        } else if (!frame.physical) {
            buttons(state, &out, 0);
        }
        if (frame.count)
            motion(state, &out, dx, dy, frame.count);
    } else {
        gesture(state, &out, ms, &frame, dx, dy);
    }

    state->previous = frame;
    state->last_ms = ms;
    return out.count;
}

TP_API int tp_advance(tp_state *state, uint64_t ms, int disconnect,
                      uint8_t reports[TP_MAX_REPORTS * TP_REPORT_BYTES])
{
    if (ms < state->last_ms)
        return -2;
    output out = {reports, 0};
    if (disconnect) {
        tp_settings settings = state->settings;
        buttons(state, &out, 0);
        tp_init(state, state->transport, &settings);
    } else {
        expire_lock(state, &out, ms);
    }
    state->last_ms = ms;
    return out.count;
}
