#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
char *sw_call(uint64_t handle,const char *request);
char *sw_wait(uint64_t handle,uint32_t milliseconds);
/* kind 0: local position + delta, 1: button, 2: scroll, 3: HID key,
 * 4: immediate pause, 5: relative sample from an already captured pointer,
 * 6: mapped side key. 1 copy, 2 paste, 3 undo, 4 redo, 5 cut, 6 select all,
 * 7 disable, 8 overview, 9 selection screenshot, 10 desktop.
 * kind 7: outward relative motion at a clipped local Windows edge only.
 * kind 8: verified local Windows button release (1..5), no OS input. */
int32_t sw_input(uint64_t handle,int32_t kind,double x,double y,double dx,double dy,int32_t code,int32_t down);
#ifdef __APPLE__
/* Current mouse ownership, independent of keyboard focus and queued UI events. */
int32_t sw_mouse_captured(uint64_t handle);
#endif
void sw_free(char *buffer);
#ifdef __cplusplus
}
#endif
