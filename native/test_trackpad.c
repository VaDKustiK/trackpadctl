#include "trackpad.h"

#include <stdio.h>
#include <stdlib.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
        exit(1); \
    } \
} while (0)

static const tp_settings defaults = {
    TP_TAP | TP_MIDDLE_ENABLED | TP_VERTICAL | TP_FINE_VERTICAL | TP_FINE_HORIZONTAL,
    100, 100, 180, 16, 24, 0, 300, 0
};

static void contact(uint8_t *record, unsigned id, int x, int y, unsigned phase)
{
    uint32_t xy = ((uint32_t)x & 0x1fff) | (((uint32_t)-y & 0x1fff) << 13) | (phase << 30);
    for (unsigned i = 0; i < 4; ++i)
        record[i] = (uint8_t)(xy >> (8 * i));
    record[4] = 40;
    record[5] = 20;
    record[6] = 15;
    record[7] = 31;
    record[8] = (uint8_t)(0x80 | id);
}

static void decode(void)
{
    uint8_t packet[30] = {2, 1};
    tp_frame frame;
    contact(packet + 12, 15, -4096, 4096, 2);
    contact(packet + 21, 1, 4095, -4095, 3);
    CHECK(tp_decode(TP_USB, packet, sizeof(packet), &frame));
    CHECK(frame.seen == 0x8002 && frame.active == 0x8000 && frame.physical == 1 && frame.count == 1);
    CHECK(frame.contacts[15].x == -4096 && frame.contacts[15].y == 4096);
    CHECK(frame.contacts[1].x == 4095 && frame.contacts[1].y == -4095 && frame.contacts[1].phase == 3);
    CHECK(frame.contacts[15].pressure == 31 && frame.contacts[15].orientation == 0);
    CHECK(!tp_decode(TP_USB, packet, 0, &frame));
    CHECK(!tp_decode(TP_USB, packet, 11, &frame));
    CHECK(!tp_decode(TP_USB, packet, sizeof(packet) - 1, &frame));
    CHECK(!tp_decode(TP_BLUETOOTH, packet, sizeof(packet), &frame));
    packet[29] = packet[20];
    CHECK(!tp_decode(TP_USB, packet, sizeof(packet), &frame));

    uint8_t bluetooth[13] = {0x31};
    contact(bluetooth + 4, 0, -100, 82, 2);
    CHECK(tp_decode(TP_BLUETOOTH, bluetooth, sizeof(bluetooth), &frame));
    CHECK(frame.active == 1 && frame.contacts[0].x == -100 && frame.contacts[0].y == 82);
}

static void motion_and_disconnect(void)
{
    tp_settings settings = defaults;
    settings.pointer_percent = 400;
    tp_state state;
    uint8_t output[TP_MAX_REPORTS * TP_REPORT_BYTES];
    uint8_t packet[21] = {2, 1};
    CHECK(tp_init(&state, TP_USB, &settings));
    contact(packet + 12, 0, -4096, 4096, 2);
    CHECK(tp_feed(&state, 0, packet, sizeof(packet), output) == 1);
    CHECK(output[0] == 2 && output[1] == TP_PRIMARY);

    contact(packet + 12, 0, 4095, -4095, 2);
    int reports = tp_feed(&state, 10, packet, sizeof(packet), output);
    CHECK(reports == 258 && reports <= TP_MAX_REPORTS);
    int dx = 0, dy = 0;
    for (int i = 0; i < reports; ++i) {
        const uint8_t *report = output + i * TP_REPORT_BYTES;
        CHECK(report[1] == TP_PRIMARY && report[2] <= 127 && report[3] >= 129);
        dx += report[2];
        dy += (int)report[3] - 256;
    }
    CHECK(dx == 32764 && dy == -32764);
    CHECK(tp_advance(&state, 9, 1, output) == -2);
    CHECK(tp_feed(&state, 11, packet, sizeof(packet) - 1, output) == -1);
    CHECK(tp_advance(&state, 11, 1, output) == 1 && output[1] == 0);
    CHECK(tp_advance(&state, 11, 1, output) == 0);
}

static void drag_lock_and_relocation(void)
{
    tp_settings settings = defaults;
    settings.three_finger_button = TP_MIDDLE;
    settings.lock_ms = 100;
    tp_state state;
    uint8_t output[TP_MAX_REPORTS * TP_REPORT_BYTES];
    uint8_t packet[39] = {2};
    CHECK(tp_init(&state, TP_USB, &settings));
    contact(packet + 12, 4, 0, 0, 2);
    contact(packet + 21, 7, 100, 0, 2);
    contact(packet + 30, 9, 200, 0, 2);
    CHECK(tp_feed(&state, 0, packet, sizeof(packet), output) == 1 && output[1] == TP_MIDDLE);
    CHECK(tp_feed(&state, 20, packet, 12, output) == 0);
    CHECK(tp_advance(&state, 119, 0, output) == 0);
    contact(packet + 12, 6, 500, 0, 2);
    CHECK(tp_feed(&state, 119, packet, 21, output) == 0);
    contact(packet + 12, 6, 505, 0, 2);
    CHECK(tp_feed(&state, 120, packet, 21, output) == 1 && output[1] == TP_MIDDLE && output[2] == 5);
    CHECK(tp_feed(&state, 130, packet, 12, output) == 0);
    CHECK(tp_advance(&state, 230, 0, output) == 1 && output[1] == 0);
    CHECK(tp_advance(&state, 231, 0, output) == 0);
}

int main(void)
{
    decode();
    motion_and_disconnect();
    drag_lock_and_relocation();
    return 0;
}
