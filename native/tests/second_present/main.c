#include <glad/glad.h>
#include <SDL2/SDL.h>
#include <FNA3D.h>
#include <switch.h>

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <pthread.h>

#define LOG_PATH "sdmc:/log_second_present.txt"

enum {
    SLOT_HZ = 60,
    RUN_SECONDS = 20,
    RUN_SLOTS = SLOT_HZ * RUN_SECONDS,
    SERIAL_BITS = 10,
    PROBE_SLACK_MS = 2,
};
_Static_assert(RUN_SLOTS / 2 < (1 << SERIAL_BITS), "serial marker must not wrap within a run");

typedef struct {
    int width, height;
    GLuint color, fbo;
} Retained;

typedef enum {
    SWAPPED,
    SKIPPED_REAL,
    DROPPED_LATE,
    DROPPED_NO_SOURCE,
    STATUS_COUNT,
} Status;

typedef struct {
    unsigned slot;
    Status status;
    uint64_t decision, draw_end, swap_start, swap_end;
} SlotSample;

static SlotSample samples[RUN_SLOTS];
static bool display_interrupted;
static Retained retained;

// Keep dispatch local, like FNA3D. On Switch the GL entry points are
// supplied by the current SDL/EGL context, not by a GL loader.
#define GL_PROCS(X) \
    X(BindFramebuffer, PFNGLBINDFRAMEBUFFERPROC, "EXT") \
    X(BindRenderbuffer, PFNGLBINDRENDERBUFFERPROC, "EXT") \
    X(RenderbufferStorage, PFNGLRENDERBUFFERSTORAGEPROC, "EXT") \
    X(FramebufferRenderbuffer, PFNGLFRAMEBUFFERRENDERBUFFERPROC, "EXT") \
    X(CheckFramebufferStatus, PFNGLCHECKFRAMEBUFFERSTATUSPROC, "EXT") \
    X(ClearColor, PFNGLCLEARCOLORPROC, "") \
    X(Clear, PFNGLCLEARPROC, "") \
    X(Enable, PFNGLENABLEPROC, "") \
    X(Scissor, PFNGLSCISSORPROC, "") \
    X(Disable, PFNGLDISABLEPROC, "") \
    X(BlitFramebuffer, PFNGLBLITFRAMEBUFFERPROC, "EXT") \
    X(GenFramebuffers, PFNGLGENFRAMEBUFFERSPROC, "EXT") \
    X(DeleteFramebuffers, PFNGLDELETEFRAMEBUFFERSPROC, "EXT") \
    X(GenRenderbuffers, PFNGLGENRENDERBUFFERSPROC, "EXT") \
    X(DeleteRenderbuffers, PFNGLDELETERENDERBUFFERSPROC, "EXT")

// glad.h provides types and aliases glName to glad_glName; keep these
// variables private rather than linking the portlib's GLAD dispatcher.
#define DECLARE(name, type, suffix) static type dispatch_##name;
GL_PROCS(DECLARE)
#undef DECLARE

static bool load_gl(void)
{
#define LOAD(name, type, suffix) \
    do { \
        dispatch_##name = (type)SDL_GL_GetProcAddress("gl" #name); \
        if (!dispatch_##name && sizeof(suffix) > 1) \
            dispatch_##name = (type)SDL_GL_GetProcAddress("gl" #name suffix); \
        if (!dispatch_##name) return false; \
    } while (0);
    GL_PROCS(LOAD)
#undef LOAD
    return true;
}

#define glad_glBindFramebuffer dispatch_BindFramebuffer
#define glad_glBindRenderbuffer dispatch_BindRenderbuffer
#define glad_glRenderbufferStorage dispatch_RenderbufferStorage
#define glad_glFramebufferRenderbuffer dispatch_FramebufferRenderbuffer
#define glad_glCheckFramebufferStatus dispatch_CheckFramebufferStatus
#define glad_glClearColor dispatch_ClearColor
#define glad_glClear dispatch_Clear
#define glad_glEnable dispatch_Enable
#define glad_glScissor dispatch_Scissor
#define glad_glDisable dispatch_Disable
#define glad_glBlitFramebuffer dispatch_BlitFramebuffer
#define glad_glGenFramebuffers dispatch_GenFramebuffers
#define glad_glDeleteFramebuffers dispatch_DeleteFramebuffers
#define glad_glGenRenderbuffers dispatch_GenRenderbuffers
#define glad_glDeleteRenderbuffers dispatch_DeleteRenderbuffers

static bool resize_retained(SDL_Window *window, Retained *retained)
{
    int width, height;
    SDL_GL_GetDrawableSize(window, &width, &height);
    if (width <= 0 || height <= 0)
        return false;
    if (width == retained->width && height == retained->height)
        return true;

    glBindRenderbuffer(GL_RENDERBUFFER, retained->color);
    glRenderbufferStorage(GL_RENDERBUFFER, GL_RGBA8, width, height);
    glBindRenderbuffer(GL_RENDERBUFFER, 0);
    glBindFramebuffer(GL_FRAMEBUFFER, retained->fbo);
    glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, retained->color);
    const GLenum status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    if (status != GL_FRAMEBUFFER_COMPLETE)
        return false;
    retained->width = width;
    retained->height = height;
    return true;
}

// Each odd slot reuses the previous even slot's GPU image. Only even slots
// generate source content; elapsed real-slot serials are never played back.
static void render_source(const Retained *retained, unsigned serial)
{
    const int w = retained->width, h = retained->height;
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, retained->fbo);
    glClearColor(0.10f, 0.12f, 0.16f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT);

    const int bar_width = w / 10;
    const int travel = w - bar_width;
    unsigned x = (serial * (unsigned)w / 105) % (2 * (unsigned)travel);
    if (x > (unsigned)travel)
        x = 2 * (unsigned)travel - x;
    glEnable(GL_SCISSOR_TEST);
    glScissor((int)x, h / 8, bar_width, h / 2);
    glClearColor(0.88f, 0.91f, 0.97f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT);
    glDisable(GL_SCISSOR_TEST);
}

static void draw_drawable(const Retained *retained, unsigned serial, bool probe)
{
    const int w = retained->width, h = retained->height;
    glBindFramebuffer(GL_READ_FRAMEBUFFER, retained->fbo);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, 0);
    glBlitFramebuffer(0, 0, w, h, 0, 0, w, h, GL_COLOR_BUFFER_BIT, GL_NEAREST);

    // The kind band and binary source serial are presentation-only; neither
    // touches the retained texture. Read the serial MSB first, left to right.
    glEnable(GL_SCISSOR_TEST);
    glScissor(0, 3 * h / 4, w, h - 3 * h / 4);
    glClearColor(probe ? 0.98f : 0.02f, probe ? 0.10f : 0.85f, probe ? 0.75f : 0.22f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT);
    const int cell = 4 * w / (5 * SERIAL_BITS);
    for (unsigned bit = 0; bit < SERIAL_BITS; ++bit) {
        const float v = (serial >> (SERIAL_BITS - 1 - bit)) & 1U;
        glScissor(w / 10 + (int)bit * cell, 13 * h / 16, cell * 4 / 5, h / 8);
        glClearColor(v, v, v, 1.0f);
        glClear(GL_COLOR_BUFFER_BIT);
    }
    glDisable(GL_SCISSOR_TEST);
}

static void on_applet_event(AppletHookType event, void *unused)
{
    (void)unused;
    if (event == AppletHookType_OnFocusState || event == AppletHookType_OnResume ||
        event == AppletHookType_OnOperationMode || event == AppletHookType_OnPerformanceMode)
        display_interrupted = true;
}

static bool poll_controls(PadState *pad, uint64_t *pressed)
{
    if (!appletMainLoop())
        return false;
    SDL_Event event;
    while (SDL_PollEvent(&event)) {
        if (event.type == SDL_QUIT)
            return false;
        if (event.type == SDL_WINDOWEVENT && event.window.event == SDL_WINDOWEVENT_SIZE_CHANGED)
            display_interrupted = true;
    }
    padUpdate(pad);
    *pressed = padGetButtonsDown(pad);
    return !(*pressed & HidNpadButton_Plus);
}

static void sleep_until(uint64_t due)
{
    uint64_t now;
    while ((now = armGetSystemTick()) < due)
        svcSleepThread(armTicksToNs(due - now));
}

static double elapsed_ms(uint64_t tick, uint64_t epoch, uint64_t hz)
{
    return tick ? (double)(tick - epoch) * 1000.0 / (double)hz : -1.0;
}

static void write_result(FILE *log, const char *reason, unsigned count, uint64_t epoch, uint64_t hz)
{
    static const char *const status_name[] = {
        [SWAPPED] = "swapped", [SKIPPED_REAL] = "skipped_real",
        [DROPPED_LATE] = "dropped_late", [DROPPED_NO_SOURCE] = "dropped_no_source",
    };
    unsigned counts[2][STATUS_COUNT] = {0};
    fputs("slot,kind,source_serial,status,due_ms,decision_ms,draw_end_ms,swap_start_ms,swap_end_ms\n", log);
    for (unsigned i = 0; i < count; ++i) {
        const SlotSample *s = &samples[i];
        const unsigned probe = s->slot & 1;
        ++counts[probe][s->status];
        fprintf(log, "%u,%s,%u,%s,%.3f,%.3f,%.3f,%.3f,%.3f\n",
                s->slot, probe ? "probe" : "real", s->slot / 2, status_name[s->status],
                elapsed_ms(epoch + s->slot * hz / SLOT_HZ, epoch, hz),
                elapsed_ms(s->decision, epoch, hz), elapsed_ms(s->draw_end, epoch, hz),
                elapsed_ms(s->swap_start, epoch, hz), elapsed_ms(s->swap_end, epoch, hz));
    }
    fprintf(log, "END reason=%s source_slots=%u source_swaps=%u source_skipped=%u"
                 " probe_slots=%u probe_swaps=%u probe_dropped_late=%u probe_dropped_no_source=%u\n",
            reason, counts[0][SWAPPED] + counts[0][SKIPPED_REAL], counts[0][SWAPPED],
            counts[0][SKIPPED_REAL], counts[1][SWAPPED] + counts[1][DROPPED_LATE] + counts[1][DROPPED_NO_SOURCE],
            counts[1][SWAPPED], counts[1][DROPPED_LATE], counts[1][DROPPED_NO_SOURCE]);
    fflush(log);
}

static bool run_test(FILE *log, SDL_Window *window, FNA3D_Device *device, const Retained *retained,
                     PadState *pad, unsigned run, bool alternating)
{
    const uint64_t hz = armGetSystemTickFreq();
    fprintf(log, "BEGIN run=%u mode=%s drawable=%dx%d operation_mode=%d nominal_seconds=%d"
                 " source_hz=%d slot_hz=%d swap_interval=1 probe_slack_ms=%d\n",
            run, alternating ? "alternating" : "real_only", retained->width, retained->height,
            (int)appletGetOperationMode(), RUN_SECONDS, SLOT_HZ / 2, SLOT_HZ, PROBE_SLACK_MS);
    fflush(log);

    display_interrupted = false;
    const uint64_t epoch = armGetSystemTick() + hz / 20;
    const uint64_t probe_slack = hz * PROBE_SLACK_MS / 1000;
    unsigned count = 0;
    unsigned retained_serial = UINT32_MAX;
    const char *reason = "complete";
    bool keep_running = true;

    for (unsigned slot = 0; slot < RUN_SLOTS; slot += alternating ? 1 : 2) {
        // Derive deadlines from the epoch, avoiding sleep or swap duration drift.
        const uint64_t due = epoch + slot * hz / SLOT_HZ;
        sleep_until(due);
        uint64_t pressed;
        if (!poll_controls(pad, &pressed)) {
            reason = "exit";
            keep_running = false;
            break;
        }
        if ((pressed & HidNpadButton_B) || display_interrupted) {
            reason = display_interrupted ? "display_interrupted" : "cancelled";
            break;
        }

        SlotSample *s = &samples[count++];
        *s = (SlotSample){.slot = slot};
        const bool probe = slot & 1;
        const unsigned serial = slot / 2;
        const uint64_t now = s->decision = armGetSystemTick();
        if (probe) {
            if (retained_serial != serial) {
                s->status = DROPPED_NO_SOURCE;
                continue;
            }
            if (now > due + probe_slack) {
                s->status = DROPPED_LATE;
                continue;
            }
        } else if (now >= epoch + (slot + 2) * hz / SLOT_HZ) {
            s->status = SKIPPED_REAL;
            continue;
        }
        if (!probe) {
            render_source(retained, serial);
            retained_serial = serial;
        }
        draw_drawable(retained, serial, probe);
        const uint64_t swap_start = s->draw_end = armGetSystemTick();
        if (probe && swap_start > due + probe_slack) {
            // Backbuffer may have been acquired; the next real blit replaces
            // every pixel before it swaps. Never queue this late probe.
            s->status = DROPPED_LATE;
            continue;
        }
        s->swap_start = swap_start;
        FNA3D_SwapBuffers(device, NULL, NULL, window);
        s->swap_end = armGetSystemTick();
    }
    if (count == (alternating ? RUN_SLOTS : RUN_SLOTS / 2))
        sleep_until(epoch + RUN_SECONDS * hz);
    write_result(log, reason, count, epoch, hz);
    return keep_running;
}

static int run_app(void)
{
    FILE *log = fopen(LOG_PATH, "w");
    if (!log) {
        perror(LOG_PATH);
        return EXIT_FAILURE;
    }
    // Match the shipped Mesa settings without reading game config or touching clocks.
    setenv("FNA3D_FORCE_DRIVER", "OpenGL", 1);
    setenv("FNA3D_OPENGL_FORCE_COMPATIBILITY_PROFILE", "1", 1);
    setenv("MESA_GLTHREAD", "true", 1);
    setenv("MESA_GLTHREAD_CORE", "1", 1);
    setenv("MESA_SWITCH_GLTHREAD", "1", 1);
    setenv("MESA_SWITCH_BUFFERS", "4", 1);
    setenv("MESA_SWITCH_GPU_WAIT", "1", 1);
    setenv("MESA_NO_ERROR", "1", 1);
    fputs("second_present v1: A=real-only X=alternating B=cancel Plus=exit\n"
          "Mesa: glthread=1 buffers=4 gpu_wait=1 no_error=1\n"
          "Times are CPU-side, relative to run epoch; -1 means not attempted.\n", log);
    fflush(log);

    SDL_Window *window = NULL;
    FNA3D_Device *device = NULL;
    retained = (Retained){0};
    int result = EXIT_FAILURE;
    const char *error = NULL;
    SDL_DisplayMode mode;
    if (SDL_Init(SDL_INIT_VIDEO) < 0 || SDL_GetCurrentDisplayMode(0, &mode) < 0) {
        error = "display init";
        goto cleanup;
    }
    const uint32_t window_flags = FNA3D_PrepareWindowAttributes();
    // Switch SDL reports a 1080p desktop even on the built-in 720p panel.
    // Its sole window is the native layer; no SDL fullscreen mode switch needed.
    const bool handheld = appletGetOperationMode() == AppletOperationMode_Handheld;
    const int width = handheld ? 1280 : mode.w;
    const int height = handheld ? 720 : mode.h;
    window = SDL_CreateWindow("Second Present", SDL_WINDOWPOS_UNDEFINED, SDL_WINDOWPOS_UNDEFINED,
                              width, height, window_flags);
    if (!window) {
        error = "SDL window";
        goto cleanup;
    }
    FNA3D_PresentationParameters presentation = {
        .backBufferWidth = width,
        .backBufferHeight = height,
        .deviceWindowHandle = window,
        .presentationInterval = FNA3D_PRESENTINTERVAL_ONE,
    };
    device = FNA3D_CreateDevice(&presentation, 0);
    if (!device) {
        error = "FNA3D OpenGL device";
        goto cleanup;
    }
    fputs("FNA3D OpenGL device created\n", log);
    fflush(log);
    if (!load_gl()) {
        error = "OpenGL framebuffer/blit support";
        goto cleanup;
    }
    fputs("GL entry points resolved\n", log);
    fflush(log);
    if (SDL_GL_SetSwapInterval(1) < 0 || SDL_GL_GetSwapInterval() != 1) {
        error = "unable to set swap interval 1";
        goto cleanup;
    }
    fputs("SDL swap interval configured\n", log);
    fflush(log);
    fprintf(log, "GL swap_interval=1 refresh_reported=%d\n", mode.refresh_rate);
    fflush(log);
    FNA3D_Vec4 initial = {0.10f, 0.12f, 0.16f, 1.0f};
    FNA3D_Clear(device, FNA3D_CLEAROPTIONS_TARGET, &initial, 1.0f, 0);
    FNA3D_SwapBuffers(device, NULL, NULL, window);
    fputs("FNA3D initial drawable presented\n", log);
    fflush(log);
    padConfigureInput(1, HidNpadStyleSet_NpadStandard);
    PadState pad;
    padInitializeDefault(&pad);
    // Pump SDL and applet events before the first offscreen allocation.
    uint64_t pressed;
    if (!poll_controls(&pad, &pressed)) {
        result = EXIT_SUCCESS;
        goto cleanup;
    }
    glGenFramebuffers(1, &retained.fbo);
    glGenRenderbuffers(1, &retained.color);
    if (!resize_retained(window, &retained)) {
        error = "retained framebuffer setup";
        goto cleanup;
    }
    fputs("Ready: A=real-only X=alternating\n", log);
    fflush(log);

    AppletHookCookie hook;
    appletHook(&hook, on_applet_event, NULL);
    unsigned run = 0;
    result = EXIT_SUCCESS;
    while (poll_controls(&pad, &pressed)) {
        if ((pressed & (HidNpadButton_A | HidNpadButton_X)) &&
            appletGetFocusState() == AppletFocusState_InFocus) {
            if (!resize_retained(window, &retained)) {
                error = "drawable changed / retained framebuffer setup";
                result = EXIT_FAILURE;
                break;
            }
            if (!run_test(log, window, device, &retained, &pad, ++run, pressed & HidNpadButton_X))
                break;
        }
        svcSleepThread(8000000);
    }
    appletUnhook(&hook);

cleanup:
    if (error)
        fprintf(log, "ERROR %s (SDL: %s)\n", error, SDL_GetError());
    if (retained.fbo)
        glDeleteFramebuffers(1, &retained.fbo);
    if (retained.color)
        glDeleteRenderbuffers(1, &retained.color);
    if (device)
        FNA3D_DestroyDevice(device);
    if (window)
        SDL_DestroyWindow(window);
    SDL_Quit();
    if (fclose(log) != 0)
        result = EXIT_FAILURE;
    return result;
}

static void *run_on_render_thread(void *unused)
{
    (void)unused;
    return (void *)(intptr_t)run_app();
}

int main(void)
{
    // Match tModLoader: SDL/EGL runs on a libnx pthread, not the entry thread.
    pthread_attr_t attr;
    if (pthread_attr_init(&attr) != 0)
        return EXIT_FAILURE;
    pthread_t thread;
    int error = pthread_attr_setstacksize(&attr, 1024 * 1024);
    if (!error)
        error = pthread_create(&thread, &attr, run_on_render_thread, NULL);
    pthread_attr_destroy(&attr);
    if (error)
        return EXIT_FAILURE;
    void *result;
    if (pthread_join(thread, &result) != 0)
        return EXIT_FAILURE;
    return (int)(intptr_t)result;
}
