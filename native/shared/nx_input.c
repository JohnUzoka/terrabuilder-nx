#include "nx_input.h"
#include "nx_input_latch.h"
#include "io_util.h"
#if defined(MONO_NX_GPU_TIMING)
#include "nx_gpu_timing.h"
#endif

#include <switch.h>
#include <SDL2/SDL.h>
#if __has_include(<FNA3D/FNA3D.h>)
#include <FNA3D/FNA3D.h>
#else
#include <FNA3D.h>
#endif
#if defined(MONO_NX_PERF_EXTRA)
#include <EGL/egl.h>
#include <glad/glad.h>
#include <limits.h>
#include <stdatomic.h>
#endif
#include <mono/metadata/loader.h>
#include <mono/metadata/appdomain.h>
#include <mono/metadata/class.h>
#include <mono/metadata/image.h>
#include <mono/metadata/object.h>
#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* Graphics-driver environment, read by Mesa when FNA3D creates its context:
 * MESA_GLTHREAD runs GL on a worker thread, taking driver work off the game thread (about
 * +4 fps in world now that the swapchain wait happens on the GPU), MESA_GLTHREAD_CORE picks
 * that worker's core (core 2 is left to the audio threads), MESA_SWITCH_BUFFERS sets the
 * swapchain size (the display only cycles two), MESA_NO_ERROR skips GL error validation.
 * Lines "KEY=VALUE" in /mono/nx_env.txt override these defaults or add variables
 * ("KEY=" sets an empty value) without rebuilding the NRO.
 * The sd card is mounted in __appInit, before constructors run.
 */
#define NX_ENV_PATH "/mono/nx_env.txt"
#ifndef MONO_NX_BUILD_MARKER
#define MONO_NX_BUILD_MARKER "unknown"
#endif
static char nx_env_summary[352];

static void nx_env_default(const char *key, const char *value)
{
    if (!getenv(key))
        setenv(key, value, 0);
}

__attribute__((constructor)) static void nx_env_init(void)
{
    nx_env_default("MESA_GLTHREAD", "true");
    nx_env_default("MESA_GLTHREAD_CORE", "1");
    nx_env_default("MESA_SWITCH_GLTHREAD", "1");
    nx_env_default("MESA_SWITCH_BUFFERS", "4");
    nx_env_default("MESA_NO_ERROR", "1");
    int overrides = 0;
    FILE *file = fopen(NX_ENV_PATH, "r");
    if (file) {
        char line[256];
        while (fgets(line, sizeof line, file)) {
            line[strcspn(line, "\r\n")] = '\0';
            char *eq = strchr(line, '=');
            if (line[0] == '#' || !eq || eq == line)
                continue;
            *eq = '\0';
            setenv(line, eq + 1, 1);
            ++overrides;
        }
        fclose(file);
    }
    const char *glthread = getenv("MESA_GLTHREAD");
    const char *core = getenv("MESA_GLTHREAD_CORE");
    const char *switch_glthread = getenv("MESA_SWITCH_GLTHREAD");
    const char *buffers = getenv("MESA_SWITCH_BUFFERS");
    const char *no_error = getenv("MESA_NO_ERROR");
    snprintf(nx_env_summary, sizeof nx_env_summary,
        "NX_ENV build=%s MESA_GLTHREAD=%s MESA_GLTHREAD_CORE=%s MESA_SWITCH_GLTHREAD=%s "
        "MESA_SWITCH_BUFFERS=%s MESA_NO_ERROR=%s; %d override(s) from %s%s",
        MONO_NX_BUILD_MARKER, glthread ? glthread : "(unset)", core ? core : "(unset)",
        switch_glthread ? switch_glthread : "(unset)", buffers ? buffers : "(unset)",
        no_error ? no_error : "(unset)", overrides,
        NX_ENV_PATH, file ? "" : " (absent)");
    /* Touch as mouse: devkitPro SDL's SWITCH_InitTouch sets SDL_TOUCH_MOUSE_EVENTS=0 at
     * default priority, so taps never reach FNA's mouse state. An override wins over that.
     * NX_TOUCH_MOUSE=0 in nx_env.txt keeps SDL's behaviour.
     */
    const char *touch = getenv("NX_TOUCH_MOUSE");
    if (!touch || strcmp(touch, "0") != 0)
        SDL_SetHintWithPriority(SDL_HINT_TOUCH_MOUSE_EVENTS, "1", SDL_HINT_OVERRIDE);
}

/* Terraria has its own gamepad keyboard. devkitPro SDL's SDL_StartTextInput always calls
 * the Switch backend, which shows the system inline keyboard over the game regardless of
 * SDL_ENABLE_SCREEN_KEYBOARD. Linked with -Wl,--wrap=SDL_StartTextInput,--wrap=SDL_StopTextInput,
 * these keep only SDL's text-event state (what SDL_IsTextInputActive reports) and never
 * touch the backend.
 */
void __wrap_SDL_StartTextInput(void)
{
    SDL_EventState(SDL_TEXTINPUT, SDL_ENABLE);
    SDL_EventState(SDL_TEXTEDITING, SDL_ENABLE);
}

void __wrap_SDL_StopTextInput(void)
{
    SDL_EventState(SDL_TEXTINPUT, SDL_DISABLE);
    SDL_EventState(SDL_TEXTEDITING, SDL_DISABLE);
}

#define NX_INPUT_CONTROLLERS 4
#define NX_INPUT_RAW_BUTTONS 28
#define NX_INPUT_POLL_NS 4000000LL
#define NX_INPUT_REPORT_SECONDS 5

/* These are the raw button orders in devkitPro SDL's switch-sdl-2.28 backend,
 * not SDL_GameControllerButton order. In particular Plus/Minus are b10/b11.
 * Zero entries replace the backend's unused BIT(31) placeholders.
 */
static const uint64_t raw_default[NX_INPUT_RAW_BUTTONS] = {
    HidNpadButton_A, HidNpadButton_B, HidNpadButton_X, HidNpadButton_Y,
    HidNpadButton_StickL, HidNpadButton_StickR,
    HidNpadButton_L, HidNpadButton_R, HidNpadButton_ZL, HidNpadButton_ZR,
    HidNpadButton_Plus, HidNpadButton_Minus,
    HidNpadButton_Left, HidNpadButton_Up, HidNpadButton_Right, HidNpadButton_Down,
    HidNpadButton_StickLLeft, HidNpadButton_StickLUp,
    HidNpadButton_StickLRight, HidNpadButton_StickLDown,
    HidNpadButton_StickRLeft, HidNpadButton_StickRUp,
    HidNpadButton_StickRRight, HidNpadButton_StickRDown,
    HidNpadButton_LeftSL, HidNpadButton_LeftSR,
    HidNpadButton_RightSL, HidNpadButton_RightSR
};

static const uint64_t raw_left_joy[NX_INPUT_RAW_BUTTONS] = {
    HidNpadButton_Down, HidNpadButton_Left, HidNpadButton_Right, HidNpadButton_Up,
    0, 0, 0, 0, HidNpadButton_LeftSL, HidNpadButton_LeftSR,
    HidNpadButton_StickL, HidNpadButton_Minus,
    HidNpadButton_StickLUp, HidNpadButton_StickLRight,
    HidNpadButton_StickLDown, HidNpadButton_StickLLeft,
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
};

static const uint64_t raw_right_joy[NX_INPUT_RAW_BUTTONS] = {
    HidNpadButton_X, HidNpadButton_A, HidNpadButton_Y, HidNpadButton_B,
    0, 0, 0, 0, HidNpadButton_RightSL, HidNpadButton_RightSR,
    HidNpadButton_StickR, HidNpadButton_Plus,
    HidNpadButton_StickRDown, HidNpadButton_StickRLeft,
    HidNpadButton_StickRUp, HidNpadButton_StickRRight,
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
};

typedef struct NxPadSample {
    uint32_t buttons;
    uint32_t device_type;
    uint32_t device_style;
    uint32_t active_style;
    uint32_t sources;
    uint8_t plus_minus; /* bit 0 = Plus held, bit 1 = Minus held, any mapping */
    bool connected;
    bool supported;
} NxPadSample;

typedef struct NxPadSlot {
    PadState pad; /* Only the worker updates this independent PadState. */
    NxPadSample sample;
    NxButtonLatch latch;
    bool sampled;
    /* Published only by BeginUpdate, never by the worker. */
    bool snapshot_ready;
    bool snapshot_supported;
    /* Set when Plus+Minus are both held, cleared once both are released. */
    bool fps_combo;
} NxPadSlot;

/* MONO_NX_PHASE_TIMING adds NX_PHASE reports and wall timing to the SDL/FNA3D
 * wrappers. The input latch itself does not depend on that timing build option.
 */
#if defined(MONO_NX_PHASE_TIMING)
typedef struct NxPhase {
    uint64_t begin;
    uint64_t first;
    uint64_t count;
    uint64_t total_count;
    uint64_t sum;
    uint64_t max;
    bool active;
} NxPhase;
#endif

static NxPadSlot slots[NX_INPUT_CONTROLLERS];
static Mutex input_lock;
static Thread input_thread;
static bool registered;
static bool worker_attempted;
static bool worker_running;
static bool stopping;
static bool fps_combo_down;
static bool fps_shown;
#if defined(MONO_NX_PHASE_TIMING)
/* Plus (raw b10) diagnostics: presses seen by the sampler, presses presented to an
 * update, and presented updates in which the game never asked for Start.
 */
#define NX_PLUS_BIT (UINT32_C(1) << 10)
static uint32_t plus_sampled;
static uint32_t plus_presented;
static uint32_t plus_unread;
static uint32_t plus_presented_last;
static bool plus_read;
static uint64_t start_tick;
static uint64_t report_tick;
static uint64_t tick_frequency;
static uint64_t updates_in_tick;
static uint64_t max_updates_in_tick;
static NxPhase tick_phase;
static NxPhase update_phase;
static NxPhase draw_phase;
static NxPhase poll_phase;
static NxPhase swap_phase;
#endif

/* Derived from the public declarations, including their calling convention. */
extern __typeof__(SDL_PollEvent) __real_SDL_PollEvent;
extern __typeof__(FNA3D_SwapBuffers) __real_FNA3D_SwapBuffers;

#if defined(MONO_NX_PERF_EXTRA)
extern __typeof__(SDL_GL_SwapWindow) __real_SDL_GL_SwapWindow;
extern __typeof__(SDL_GL_DeleteContext) __real_SDL_GL_DeleteContext;

#if defined(MONO_NX_TMOD_FRAME_STATS)
void mono_nx_frame_stats_swap(SDL_Window *window, bool copied);
#endif

#if defined(MONO_NX_SALTYNX)
void mono_nx_saltynx_present(uint32_t width, uint32_t height);
#endif

static void extra_swap_window(SDL_Window *window, bool copied)
{
#if defined(MONO_NX_TMOD_FRAME_STATS)
    mono_nx_frame_stats_swap(window, copied);
#else
    (void)copied;
    __real_SDL_GL_SwapWindow(window);
#endif
}

/* One extra attempt during the next 60 Hz slot, plus the same 2 ms margin as
 * second_present. Anchor it before the real SDL swap so a slow swap consumes
 * time rather than extending the deadline. Never sleep or move a late attempt.
 */
#define NX_EXTRA_HZ 60
#define NX_EXTRA_SLACK_MS 2
#define NX_EXTRA_GL_PROCS(X) \
    X(BindFramebuffer, PFNGLBINDFRAMEBUFFERPROC, "EXT") \
    X(BindRenderbuffer, PFNGLBINDRENDERBUFFERPROC, "EXT") \
    X(RenderbufferStorage, PFNGLRENDERBUFFERSTORAGEPROC, "EXT") \
    X(FramebufferRenderbuffer, PFNGLFRAMEBUFFERRENDERBUFFERPROC, "EXT") \
    X(CheckFramebufferStatus, PFNGLCHECKFRAMEBUFFERSTATUSPROC, "EXT") \
    X(BlitFramebuffer, PFNGLBLITFRAMEBUFFERPROC, "EXT") \
    X(GenFramebuffers, PFNGLGENFRAMEBUFFERSPROC, "EXT") \
    X(DeleteFramebuffers, PFNGLDELETEFRAMEBUFFERSPROC, "EXT") \
    X(GenRenderbuffers, PFNGLGENRENDERBUFFERSPROC, "EXT") \
    X(DeleteRenderbuffers, PFNGLDELETERENDERBUFFERSPROC, "EXT") \
    X(GetIntegerv, PFNGLGETINTEGERVPROC, "") \
    X(IsEnabled, PFNGLISENABLEDPROC, "") \
    X(Enable, PFNGLENABLEPROC, "") \
    X(Disable, PFNGLDISABLEPROC, "")

static struct {
#define NX_EXTRA_DECLARE(name, type, suffix) type name;
    NX_EXTRA_GL_PROCS(NX_EXTRA_DECLARE)
#undef NX_EXTRA_DECLARE
} extra_gl;

typedef struct NxExtraDrawable {
    SDL_Window *window;
    EGLSurface surface;
    unsigned epoch;
    int width, height;
} NxExtraDrawable;

/* GL objects and counters are owned by the game/video thread. Only the applet
 * hook's generation is shared. The thread-local flag limits capture to the
 * SDL call nested inside the real FNA3D swap, not unrelated SDL users.
 */
static _Thread_local bool extra_in_fna_swap;
static atomic_uint extra_drawable_epoch;
static struct {
    bool enabled, pending, gl_loaded;
    SDL_GLContext context;
    NxExtraDrawable captured_drawable;
    GLuint fbo, color;
    int width, height;
    AppletHookCookie applet_hook;
    uint64_t hz, max_age, full_swap_tick, report_tick;
    uint64_t full, captured, missing_context, missing_drawable, missing_gl;
    uint64_t requested, submitted, no_source, changed, late;
} extra;

static bool extra_load_gl(void)
{
#define NX_EXTRA_LOAD(name, type, suffix) \
    do { \
        extra_gl.name = (type)SDL_GL_GetProcAddress("gl" #name); \
        if (!extra_gl.name && sizeof(suffix) > 1) \
            extra_gl.name = (type)SDL_GL_GetProcAddress("gl" #name suffix); \
        if (!extra_gl.name) \
            return false; \
    } while (0);
    NX_EXTRA_GL_PROCS(NX_EXTRA_LOAD)
#undef NX_EXTRA_LOAD
    return true;
}
#undef NX_EXTRA_GL_PROCS

static void extra_applet_event(AppletHookType event, void *unused)
{
    (void)unused;
    if (event == AppletHookType_OnFocusState || event == AppletHookType_OnResume ||
        event == AppletHookType_OnOperationMode || event == AppletHookType_OnPerformanceMode)
        atomic_fetch_add_explicit(&extra_drawable_epoch, 1, memory_order_relaxed);
}

static void extra_poll_event(const SDL_Event *event, int found)
{
    if (!extra.enabled || !found || !event || event->type != SDL_WINDOWEVENT)
        return;
    switch (event->window.event) {
    case SDL_WINDOWEVENT_SHOWN:
    case SDL_WINDOWEVENT_HIDDEN:
    case SDL_WINDOWEVENT_RESIZED:
    case SDL_WINDOWEVENT_SIZE_CHANGED:
    case SDL_WINDOWEVENT_MINIMIZED:
    case SDL_WINDOWEVENT_RESTORED:
    case SDL_WINDOWEVENT_FOCUS_GAINED:
    case SDL_WINDOWEVENT_FOCUS_LOST:
    case SDL_WINDOWEVENT_DISPLAY_CHANGED:
        atomic_fetch_add_explicit(&extra_drawable_epoch, 1, memory_order_relaxed);
        break;
    }
}

static void extra_report(uint64_t now, const char *reason)
{
    if (!reason && now - extra.report_tick < extra.hz * NX_INPUT_REPORT_SECONDS)
        return;
    extra.report_tick = now;
    io_debugf("NX_EXTRA %s totals full=%" PRIu64 " captured=%" PRIu64
        " capture_context=%" PRIu64 " capture_drawable=%" PRIu64 " capture_gl=%" PRIu64
        " requested=%" PRIu64 " submitted=%" PRIu64 " no_source=%" PRIu64
        " drawable_changed=%" PRIu64 " late=%" PRIu64,
        reason ? reason : "active", extra.full, extra.captured, extra.missing_context,
        extra.missing_drawable, extra.missing_gl, extra.requested, extra.submitted,
        extra.no_source, extra.changed, extra.late);
}

/* The Switch SDL driver has one native window. Use the same dimensions as
 * Mesa's window-surface allocator; legacy Switch EGL does not fill EGL_WIDTH
 * and EGL_HEIGHT for window surfaces. The EGL handle also detects replacement.
 */
static bool extra_get_drawable(SDL_Window *window, NxExtraDrawable *out)
{
    if (!window || SDL_GL_GetCurrentWindow() != window ||
        (SDL_GetWindowFlags(window) & (SDL_WINDOW_HIDDEN | SDL_WINDOW_MINIMIZED)) ||
        appletGetFocusState() != AppletFocusState_InFocus)
        return false;
    const unsigned epoch = atomic_load_explicit(&extra_drawable_epoch, memory_order_relaxed);
    const EGLSurface surface = eglGetCurrentSurface(EGL_DRAW);
    u32 width, height;
    if (surface == EGL_NO_SURFACE || eglGetCurrentSurface(EGL_READ) != surface ||
        R_FAILED(nwindowGetDimensions(nwindowGetDefault(), &width, &height)) ||
        !width || !height || width > INT_MAX || height > INT_MAX)
        return false;
    *out = (NxExtraDrawable){window, surface, epoch, (int)width, (int)height};
    return true;
}

static void extra_forget_objects(void)
{
    extra.fbo = extra.color = 0;
    extra.width = extra.height = 0;
}

static void extra_delete_objects(void)
{
    if (extra.fbo)
        extra_gl.DeleteFramebuffers(1, &extra.fbo);
    if (extra.color)
        extra_gl.DeleteRenderbuffers(1, &extra.color);
    extra_forget_objects();
}

/* Only call this with the owner context current. Do not leave GL bindings
 * different from FNA3D's cache. Reuse storage until the native size changes.
 */
static bool extra_resize(int width, int height)
{
    if (extra.width == width && extra.height == height)
        return extra.fbo != 0;
    extra_delete_objects();
    extra_gl.GenFramebuffers(1, &extra.fbo);
    extra_gl.GenRenderbuffers(1, &extra.color);
    if (extra.fbo && extra.color) {
        GLint previous_renderbuffer, previous_draw;
        extra_gl.GetIntegerv(GL_RENDERBUFFER_BINDING, &previous_renderbuffer);
        extra_gl.GetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &previous_draw);
        extra_gl.BindRenderbuffer(GL_RENDERBUFFER, extra.color);
        /* The pinned Switch EGL window format is single-sample RGBA8 UNORM. */
        extra_gl.RenderbufferStorage(GL_RENDERBUFFER, GL_RGBA8, width, height);
        extra_gl.BindRenderbuffer(GL_RENDERBUFFER, (GLuint)previous_renderbuffer);
        extra_gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER, extra.fbo);
        extra_gl.FramebufferRenderbuffer(GL_DRAW_FRAMEBUFFER, GL_COLOR_ATTACHMENT0,
            GL_RENDERBUFFER, extra.color);
        const GLenum status = extra_gl.CheckFramebufferStatus(GL_DRAW_FRAMEBUFFER);
        extra_gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER, (GLuint)previous_draw);
        if (status != GL_FRAMEBUFFER_COMPLETE)
            extra_delete_objects();
    } else {
        extra_delete_objects();
    }
    /* Do not retry a failed allocation on every swap. */
    extra.width = width;
    extra.height = height;
    return extra.fbo != 0;
}

static void extra_blit(GLuint read, GLuint draw)
{
    GLint previous_read, previous_draw;
    extra_gl.GetIntegerv(GL_READ_FRAMEBUFFER_BINDING, &previous_read);
    extra_gl.GetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &previous_draw);
    const bool scissor = extra_gl.IsEnabled(GL_SCISSOR_TEST);
    if (scissor)
        extra_gl.Disable(GL_SCISSOR_TEST);
    if (read != (GLuint)previous_read)
        extra_gl.BindFramebuffer(GL_READ_FRAMEBUFFER, read);
    if (draw != (GLuint)previous_draw)
        extra_gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER, draw);
    extra_gl.BlitFramebuffer(0, 0, extra.width, extra.height, 0, 0, extra.width, extra.height,
        GL_COLOR_BUFFER_BIT, GL_NEAREST);
    if (draw != (GLuint)previous_draw)
        extra_gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER, (GLuint)previous_draw);
    if (read != (GLuint)previous_read)
        extra_gl.BindFramebuffer(GL_READ_FRAMEBUFFER, (GLuint)previous_read);
    if (scissor)
        extra_gl.Enable(GL_SCISSOR_TEST);
}

static void extra_capture(SDL_Window *window)
{
    SDL_GLContext context = SDL_GL_GetCurrentContext();
    if (!context || (extra.context && context != extra.context)) {
        ++extra.missing_context;
        return;
    }
    NxExtraDrawable drawable;
    if (!extra_get_drawable(window, &drawable)) {
        ++extra.missing_drawable;
        return;
    }
    if (!extra.context) {
        extra.context = context;
        extra.gl_loaded = extra_load_gl();
    }
    if (!extra.gl_loaded || !extra_resize(drawable.width, drawable.height)) {
        ++extra.missing_gl;
        return;
    }
    extra_blit(0, extra.fbo);
    extra.captured_drawable = drawable;
    extra.pending = true;
    ++extra.captured;
    extra.full_swap_tick = armGetSystemTick();
}

void SDLCALL __wrap_SDL_GL_SwapWindow(SDL_Window *window)
{
    if (extra_in_fna_swap) {
        extra_in_fna_swap = false;
        extra_capture(window);
    }
    extra_swap_window(window, false);
#if defined(MONO_NX_SALTYNX)
    /* A regular present: the game's own frame, not an extra copy. SaltyNX overlays read the rate and
     * resolution from a block this port fills in itself (saltynx_fps.c). */
    int drawable_w = 0, drawable_h = 0;
    SDL_GL_GetDrawableSize(window, &drawable_w, &drawable_h);
    mono_nx_saltynx_present((uint32_t)drawable_w, (uint32_t)drawable_h);
#endif
}

void SDLCALL __wrap_SDL_GL_DeleteContext(SDL_GLContext context)
{
    if (context && context == extra.context) {
        extra.pending = false;
        if (context == SDL_GL_GetCurrentContext())
            extra_delete_objects();
        else
            extra_forget_objects(); /* A noncurrent FNA context owns and frees its objects. */
        extra.context = NULL;
    }
    __real_SDL_GL_DeleteContext(context);
}

static void extra_set_mode(mono_bool enabled)
{
    const bool on = enabled != 0;
    if (extra.enabled == on)
        return;
    extra.enabled = on;
    extra.pending = false;
    if (on) {
        extra.hz = armGetSystemTickFreq();
        extra.max_age = extra.hz / NX_EXTRA_HZ + extra.hz * NX_EXTRA_SLACK_MS / 1000;
        appletHook(&extra.applet_hook, extra_applet_event, NULL);
    } else {
        appletUnhook(&extra.applet_hook);
        if (extra.context && extra.context == SDL_GL_GetCurrentContext()) {
            extra_delete_objects();
            extra.context = NULL;
        }
    }
    extra_report(armGetSystemTick(), on ? "enabled" : "disabled");
}

static void extra_present(void)
{
    if (!extra.enabled)
        return;
    ++extra.requested;
    const uint64_t now = armGetSystemTick();
    if (!extra.pending) {
        ++extra.no_source;
    } else {
        /* An attempt consumes the image, even if the drawable or timing is no longer safe. */
        extra.pending = false;
        const NxExtraDrawable *source = &extra.captured_drawable;
        NxExtraDrawable current;
        if (now - extra.full_swap_tick > extra.max_age) {
            ++extra.late;
        } else if (SDL_GL_GetCurrentContext() != extra.context ||
            !extra_get_drawable(source->window, &current) ||
            current.surface != source->surface || current.epoch != source->epoch ||
            current.width != source->width || current.height != source->height) {
            ++extra.changed;
        } else {
            extra_blit(extra.fbo, 0);
            if (armGetSystemTick() - extra.full_swap_tick > extra.max_age) {
                ++extra.late;
            } else if (atomic_load_explicit(&extra_drawable_epoch, memory_order_relaxed) != source->epoch) {
                ++extra.changed;
            } else {
                extra_swap_window(source->window, true);
                ++extra.submitted;
            }
        }
    }
    extra_report(now, NULL);
}
#endif

static NxPadSample read_pad(unsigned index)
{
    NxPadSample sample = {0};
    PadState *pad = &slots[index].pad;
    padUpdate(pad);
    sample.connected = padIsConnected(pad);
    sample.device_type = hidGetNpadDeviceType((HidNpadIdType)index);
    sample.device_style = hidGetNpadStyleSet((HidNpadIdType)index);
    sample.active_style = padGetStyleSet(pad);
    sample.sources = pad->active_id_mask | (padIsHandheld(pad) ? 0x100u : 0u);

    const uint32_t supported_styles = HidNpadStyleTag_NpadFullKey |
        HidNpadStyleTag_NpadHandheld | HidNpadStyleTag_NpadJoyDual |
        HidNpadStyleTag_NpadJoyLeft | HidNpadStyleTag_NpadJoyRight;
    sample.supported = ((sample.device_style | sample.active_style) &
        ~supported_styles) == 0;
    if (!sample.connected || !sample.supported)
        return sample;

    /* Match SDL's selection even for slot zero's default/handheld aggregate. */
    const uint64_t *mapping = raw_default;
    if (!(sample.device_style & HidNpadStyleTag_NpadJoyDual)) {
        if (sample.device_type & HidDeviceTypeBits_JoyLeft)
            mapping = raw_left_joy;
        else if (sample.device_type & HidDeviceTypeBits_JoyRight)
            mapping = raw_right_joy;
    }
    uint64_t held = padGetButtons(pad);
    sample.plus_minus = ((held & HidNpadButton_Plus) ? 1u : 0u) |
        ((held & HidNpadButton_Minus) ? 2u : 0u);
    for (unsigned button = 0; button < NX_INPUT_RAW_BUTTONS; ++button) {
        if (held & mapping[button])
            sample.buttons |= UINT32_C(1) << button;
    }
    return sample;
}

static void publish_sample(NxPadSlot *slot, NxPadSample sample)
{
    const NxPadSample *old = &slot->sample;
    if (!slot->sampled || sample.connected != old->connected ||
        sample.supported != old->supported || sample.sources != old->sources ||
        sample.device_type != old->device_type ||
        sample.device_style != old->device_style ||
        sample.active_style != old->active_style) {
        nx_button_latch_reset(&slot->latch);
    }
#if defined(MONO_NX_PHASE_TIMING)
    if ((sample.plus_minus & 1u) && !(old->plus_minus & 1u))
        ++plus_sampled;
#endif
    slot->sample = sample;
    slot->sampled = true;
    nx_button_latch_sample(&slot->latch, sample.buttons);
}

static void input_worker(void *unused)
{
    (void)unused;
    for (;;) {
        mutexLock(&input_lock);
        bool stop = stopping;
        mutexUnlock(&input_lock);
        if (stop)
            break;

        NxPadSample samples[NX_INPUT_CONTROLLERS];
        for (unsigned i = 0; i < NX_INPUT_CONTROLLERS; ++i)
            samples[i] = read_pad(i);

        mutexLock(&input_lock);
        for (unsigned i = 0; i < NX_INPUT_CONTROLLERS; ++i)
            publish_sample(&slots[i], samples[i]);
        mutexUnlock(&input_lock);

        /* Never spin or call SDL/Mono/logging here, including on disconnect. */
        svcSleepThread(NX_INPUT_POLL_NS);
    }
}

/* All callers are managed game-thread hooks, never the sampling worker. */
static void ensure_worker(void)
{
    if (worker_attempted || stopping || !SDL_WasInit(SDL_INIT_JOYSTICK))
        return;
    worker_attempted = true;
    padInitializeDefault(&slots[0].pad);
    for (unsigned i = 1; i < NX_INPUT_CONTROLLERS; ++i)
        padInitialize(&slots[i].pad, (HidNpadIdType)(HidNpadIdType_No1 + i));

    /* One priority above the usual 0x2C main thread lets sampling preempt a
     * CPU-bound managed update on the default core, then sleep for four ms.
     * Same-priority polling on that core would not reliably capture slow ticks.
     */
    Result rc = threadCreate(&input_thread, input_worker, NULL, NULL,
        0x4000, 0x2B, -2);
    if (R_FAILED(rc)) {
        io_debugf("NX_INPUT threadCreate failed: 0x%08x; using SDL buttons", (unsigned)rc);
        return;
    }
    rc = threadStart(&input_thread);
    if (R_FAILED(rc)) {
        io_debugf("NX_INPUT threadStart failed: 0x%08x; using SDL buttons", (unsigned)rc);
        Result close_rc = threadClose(&input_thread);
        if (R_FAILED(close_rc))
            io_debugf("NX_INPUT threadClose after start failure: 0x%08x", (unsigned)close_rc);
        return;
    }
    worker_running = true;
    io_debugf("NX_INPUT sampler started: 4 pads, 4ms, priority=0x2B; raw buttons latched per update");
}

#if defined(MONO_NX_PHASE_TIMING)
static void begin_phase(NxPhase *phase, uint64_t now)
{
    if (phase->first == UINT64_MAX)
        phase->first = now - start_tick;
    phase->begin = now;
    phase->active = true;
}

static void record_phase(NxPhase *phase, uint64_t begin, uint64_t now)
{
    uint64_t first = begin - start_tick;
    if (first < phase->first)
        phase->first = first;
    uint64_t duration = now - begin;
    ++phase->count;
    ++phase->total_count;
    phase->sum += duration;
    if (duration > phase->max)
        phase->max = duration;
}

static void end_phase(NxPhase *phase, uint64_t now)
{
    if (!phase->active)
        return;
    phase->active = false;
    record_phase(phase, phase->begin, now);
}

static double milliseconds(uint64_t ticks)
{
    return (double)ticks * 1000.0 / (double)tick_frequency;
}

static double first_seconds(const NxPhase *phase)
{
    return phase->first == UINT64_MAX ? -1.0 :
        (double)phase->first / (double)tick_frequency;
}

static void reset_interval(NxPhase *phase)
{
    phase->count = 0;
    phase->sum = 0;
    phase->max = 0;
}

static void report_phases(uint64_t now, bool final)
{
    if (!final && now - report_tick < tick_frequency * NX_INPUT_REPORT_SECONDS)
        return;
    io_debugf("NX_PHASE%s elapsed=%.3fs window=%.3fs "
        "tick=%" PRIu64 "/%" PRIu64 " sum/max=%.3f/%.3fms "
        "update=%" PRIu64 "/%" PRIu64 " sum/max=%.3f/%.3fms "
        "draw=%" PRIu64 "/%" PRIu64 " sum/max=%.3f/%.3fms "
        "max_updates_tick=%" PRIu64 " first_tick/update/draw=%.3f/%.3f/%.3fs "
        "poll=%" PRIu64 "/%" PRIu64 " sum/max=%.3f/%.3fms "
        "swap=%" PRIu64 "/%" PRIu64 " sum/max=%.3f/%.3fms",
        final ? " final" : "", milliseconds(now - start_tick) / 1000.0,
        milliseconds(now - report_tick) / 1000.0,
        tick_phase.count, tick_phase.total_count,
        milliseconds(tick_phase.sum), milliseconds(tick_phase.max),
        update_phase.count, update_phase.total_count,
        milliseconds(update_phase.sum), milliseconds(update_phase.max),
        draw_phase.count, draw_phase.total_count,
        milliseconds(draw_phase.sum), milliseconds(draw_phase.max),
        max_updates_in_tick, first_seconds(&tick_phase),
        first_seconds(&update_phase), first_seconds(&draw_phase),
        poll_phase.count, poll_phase.total_count,
        milliseconds(poll_phase.sum), milliseconds(poll_phase.max),
        swap_phase.count, swap_phase.total_count,
        milliseconds(swap_phase.sum), milliseconds(swap_phase.max));
    reset_interval(&tick_phase);
    reset_interval(&update_phase);
    reset_interval(&draw_phase);
    reset_interval(&poll_phase);
    reset_interval(&swap_phase);
    max_updates_in_tick = 0;
    report_tick = now;
#if defined(MONO_NX_GPU_TIMING)
    nx_gpu_report(final);
#endif
}

static void begin_tick(void)
{
    begin_phase(&tick_phase, armGetSystemTick());
    updates_in_tick = 0;
    ensure_worker();
}

static void end_tick(void)
{
    uint64_t now = armGetSystemTick();
    if (tick_phase.active && updates_in_tick > max_updates_in_tick)
        max_updates_in_tick = updates_in_tick;
    end_phase(&tick_phase, now);
    report_phases(now, false);
}
#else
static void begin_tick(void) { ensure_worker(); }
static void end_tick(void) {}
#endif

/* Plus+Minus toggles Terraria's frame-rate display (the game's F10) by setting
 * Terraria.Main.showFrameRate directly; the embedding calls switch to GC-unsafe
 * mode themselves. Game thread only, from the BeginUpdate hook.
 */
static void toggle_fps_display(void)
{
    static MonoVTable *vtable;
    static MonoClassField *field;
    static bool failed;
    if (failed)
        return;
    if (!field) {
        MonoImage *image = mono_image_loaded("Terraria");
        if (!image)
            image = mono_image_loaded("tModLoader");
        MonoClass *klass = image ? mono_class_from_name(image, "Terraria", "Main") : NULL;
        field = klass ? mono_class_get_field_from_name(klass, "showFrameRate") : NULL;
        vtable = field ? mono_class_vtable(mono_get_root_domain(), klass) : NULL;
        if (!vtable) {
            failed = true;
            field = NULL;
            io_debugf("NX_INPUT FPS toggle unavailable: Terraria.Main.showFrameRate not found");
            return;
        }
    }
    fps_shown = !fps_shown;
    MonoBoolean value = fps_shown;
    mono_field_static_set_value(vtable, field, &value);
    io_debugf("NX_INPUT Plus+Minus: FPS display %s", fps_shown ? "on" : "off");
}

static void begin_update(void)
{
    ensure_worker();
    if (worker_running) {
        bool combo = false;
        mutexLock(&input_lock);
        for (unsigned i = 0; i < NX_INPUT_CONTROLLERS; ++i) {
            NxPadSlot *slot = &slots[i];
            nx_button_latch_advance(&slot->latch);
            slot->snapshot_ready = slot->sampled;
            slot->snapshot_supported = slot->sample.supported;
            uint8_t plus_minus = slot->sample.connected ? slot->sample.plus_minus : 0;
            if (plus_minus == 3u && slot->sample.supported)
                slot->fps_combo = true;
            else if (plus_minus == 0)
                slot->fps_combo = false;
            if (slot->fps_combo) {
                /* Only full controllers can hold both, so the raw order is
                 * raw_default (Plus b10, Minus b11). Hide them from the game.
                 */
                slot->latch.presented &= ~((UINT32_C(1) << 10) | (UINT32_C(1) << 11));
                combo = true;
            }
        }
#if defined(MONO_NX_PHASE_TIMING)
        uint32_t plus_now = slots[0].latch.presented & NX_PLUS_BIT;
        if (plus_presented_last && !plus_read)
            ++plus_unread;
        if (plus_now && !plus_presented_last) {
            ++plus_presented;
            io_debugf("NX_INPUT Plus press: sampled=%u presented=%u presented_unread=%u",
                (unsigned)plus_sampled, (unsigned)plus_presented, (unsigned)plus_unread);
        }
        plus_presented_last = plus_now;
        plus_read = false;
#endif
        mutexUnlock(&input_lock);
        if (combo && !fps_combo_down)
            toggle_fps_display();
        fps_combo_down = combo;
    }
#if defined(MONO_NX_PHASE_TIMING)
    if (tick_phase.active)
        ++updates_in_tick;
    begin_phase(&update_phase, armGetSystemTick());
#endif
}

#if defined(MONO_NX_PHASE_TIMING)
static void end_update(void)
{
    end_phase(&update_phase, armGetSystemTick());
}

static void begin_draw(void)
{
    begin_phase(&draw_phase, armGetSystemTick());
}

static void end_draw(void)
{
    end_phase(&draw_phase, armGetSystemTick());
}
#else
static void end_update(void) {}
static void begin_draw(void) {}
static void end_draw(void) {}
#endif

#if defined(MONO_NX_SWKBD)
/* System keyboard for Terraria text boxes (tModLoader builds).
 *
 * Every text box in tModLoader, vanilla Terraria and the curated mods sets
 * Terraria.GameInput.PlayerInput.WritingText while it is focused, then reads typed
 * characters with Main.GetInputText; PlayerInput.UpdateInput clears the flag every update.
 * FNA drains SDL's queue at the start of each tick, so when a drain ends (SDL_PollEvent
 * returns 0) the flag still holds what the previous frame's Draw left. When it turns on,
 * the launcher shows the system keyboard (swkbdShow; the game thread waits until it
 * closes), waits for the pad buttons and the touch screen to be released, and returns the
 * text through FNA's own path as SDL_TEXTINPUT events. Terraria keeps at most 10 typed
 * characters per update (Main.keyCount), so a drain delivers only as many UTF-16 units as
 * that buffer has room for and later ticks deliver the rest. Cancel (B) types nothing.
 *
 * One keyboard per focus: the flag must stay off for NX_SWKBD_REARM_DRAINS drains in a row
 * (a tick whose Draw is skipped leaves it off for one) before the next rising edge opens
 * it again. Screens that keep a filter box active the whole time they are open (mod list,
 * mod sources, mod browser, achievements) never open it.
 *
 * SDL's own text input stays off (__wrap_SDL_StartTextInput): devkitPro SDL stops polling
 * touch, mouse and USB keyboards while it is on, and its inline keyboard lets the game act
 * on the same button presses.
 */
#define NX_SWKBD_MAX_CHARS 256
#define NX_SWKBD_TERRARIA_KEYS 10
#define NX_SWKBD_REARM_DRAINS 20
#define NX_SWKBD_STALL_DRAINS 600

/* MONO_API in mono/utils/mono-threads-api.h, which the installed headers omit. */
extern void *mono_threads_enter_gc_unsafe_region(void **stackdata);
extern void mono_threads_exit_gc_unsafe_region(void *cookie, void **stackdata);

static struct {
    bool resolved;
    bool disabled;
    bool focus_used;
    unsigned off_drains;
    unsigned stall_drains;
    Handle thread;
    MonoVTable *input_vtable;
    MonoVTable *main_vtable;
    MonoClassField *writing_text;
    MonoClassField *key_count;
    MonoClassField *game_menu;
    MonoClassField *menu_ui;
    MonoClassField *ingame_ui;
    MonoClassField *current_state;
    size_t length;
    size_t delivered;
    char text[NX_SWKBD_MAX_CHARS * 4 + 1];
} swkbd;

static bool swkbd_resolve(void)
{
    if (swkbd.resolved)
        return !swkbd.disabled;
    swkbd.resolved = true;
    MonoImage *image = mono_image_loaded("tModLoader");
    MonoClass *input = image ? mono_class_from_name(image, "Terraria.GameInput", "PlayerInput") : NULL;
    MonoClass *main_class = image ? mono_class_from_name(image, "Terraria", "Main") : NULL;
    MonoClass *ui = image ? mono_class_from_name(image, "Terraria.UI", "UserInterface") : NULL;
    if (input) {
        swkbd.writing_text = mono_class_get_field_from_name(input, "WritingText");
        swkbd.input_vtable = mono_class_vtable(mono_get_root_domain(), input);
    }
    if (main_class) {
        swkbd.key_count = mono_class_get_field_from_name(main_class, "keyCount");
        swkbd.game_menu = mono_class_get_field_from_name(main_class, "gameMenu");
        swkbd.menu_ui = mono_class_get_field_from_name(main_class, "MenuUI");
        swkbd.ingame_ui = mono_class_get_field_from_name(main_class, "InGameUI");
        swkbd.main_vtable = mono_class_vtable(mono_get_root_domain(), main_class);
    }
    if (ui)
        swkbd.current_state = mono_class_get_field_from_name(ui, "_currentState");
    if (!swkbd.writing_text || !swkbd.input_vtable || !swkbd.key_count || !swkbd.game_menu ||
        !swkbd.menu_ui || !swkbd.ingame_ui || !swkbd.main_vtable || !swkbd.current_state) {
        swkbd.disabled = true;
        io_debugf("NX_SWKBD disabled: tModLoader's PlayerInput/Main/UserInterface fields not found");
        return false;
    }
    io_debugf("NX_SWKBD ready: the system keyboard opens when a text box takes input");
    return true;
}

/* Name of the open screen if it keeps a filter box active while open, else NULL. Object
 * references are read in GC-unsafe mode so a collection cannot move them meanwhile.
 */
static const char *swkbd_always_on_screen(void)
{
    static const char *const screens[] = { "UIMods", "UIModSources", "UIModBrowser", "UIAchievementsMenu" };
    MonoBoolean in_menu = 0;
    mono_field_static_get_value(swkbd.main_vtable, swkbd.game_menu, &in_menu);
    void *stackdata;
    void *cookie = mono_threads_enter_gc_unsafe_region(&stackdata);
    MonoObject *ui = NULL;
    MonoObject *state = NULL;
    mono_field_static_get_value(swkbd.main_vtable, in_menu ? swkbd.menu_ui : swkbd.ingame_ui, &ui);
    if (ui)
        mono_field_get_value(ui, swkbd.current_state, &state);
    const char *name = state ? mono_class_get_name(mono_object_get_class(state)) : NULL;
    mono_threads_exit_gc_unsafe_region(cookie, &stackdata);
    for (size_t i = 0; name && i < sizeof screens / sizeof screens[0]; ++i) {
        if (strcmp(name, screens[i]) == 0)
            return screens[i];
    }
    return NULL;
}

/* The keyboard closes on a button press or a tap; that press must not reach the game. */
static void swkbd_wait_for_release(void)
{
    const uint64_t buttons = HidNpadButton_A | HidNpadButton_B | HidNpadButton_X |
        HidNpadButton_Y | HidNpadButton_StickL | HidNpadButton_StickR | HidNpadButton_L |
        HidNpadButton_R | HidNpadButton_ZL | HidNpadButton_ZR | HidNpadButton_Plus |
        HidNpadButton_Minus | HidNpadButton_Left | HidNpadButton_Up | HidNpadButton_Right |
        HidNpadButton_Down | HidNpadButton_LeftSL | HidNpadButton_LeftSR |
        HidNpadButton_RightSL | HidNpadButton_RightSR;
    PadState pad;
    padInitializeDefault(&pad);
    for (int i = 0; i < 200; ++i) {
        padUpdate(&pad);
        HidTouchScreenState touch = {0};
        bool touching = hidGetTouchScreenStates(&touch, 1) > 0 && touch.count > 0;
        if (!(padGetButtons(&pad) & buttons) && !touching)
            return;
        svcSleepThread(10000000LL);
    }
    io_debugf("NX_SWKBD input still held 2 s after the keyboard closed");
}

static void swkbd_show(void)
{
    SwkbdConfig config;
    Result rc = swkbdCreate(&config, 0);
    if (R_FAILED(rc)) {
        io_debugf("NX_SWKBD swkbdCreate failed: 0x%08x", (unsigned)rc);
        return;
    }
    swkbdConfigMakePresetDefault(&config);
    swkbdConfigSetStringLenMax(&config, NX_SWKBD_MAX_CHARS);
    uint64_t begin = armGetSystemTick();
    swkbd.text[0] = '\0';
    rc = swkbdShow(&config, swkbd.text, sizeof swkbd.text);
    swkbdClose(&config);
    double seconds = (double)(armGetSystemTick() - begin) / (double)armGetSystemTickFreq();
    swkbd_wait_for_release();
    swkbd.length = R_SUCCEEDED(rc) ? strnlen(swkbd.text, sizeof swkbd.text - 1) : 0;
    swkbd.delivered = 0;
    swkbd.stall_drains = 0;
    io_debugf("NX_SWKBD closed after %.1f s: rc=0x%08x, %zu bytes to type", seconds,
        (unsigned)rc, swkbd.length);
}

/* Fills *event with the next SDL_TEXTINPUT chunk that fits Terraria's key buffer. */
static int swkbd_deliver(SDL_Event *event)
{
    int32_t used = NX_SWKBD_TERRARIA_KEYS;
    mono_field_static_get_value(swkbd.main_vtable, swkbd.key_count, &used);
    int room = NX_SWKBD_TERRARIA_KEYS - used;
    if (room <= 0) {
        if (++swkbd.stall_drains >= NX_SWKBD_STALL_DRAINS) {
            io_debugf("NX_SWKBD dropped %zu undelivered bytes: the text box stopped reading",
                swkbd.length - swkbd.delivered);
            swkbd.length = swkbd.delivered = 0;
        }
        return 0;
    }
    size_t start = swkbd.delivered;
    size_t end = start;
    int units = 0;
    while (end < swkbd.length) {
        unsigned char lead = (unsigned char)swkbd.text[end];
        size_t bytes = lead < 0xC0 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
        int needed = bytes == 4 ? 2 : 1; /* UTF-16 units FNA hands to Terraria */
        if (end + bytes > swkbd.length) {
            swkbd.length = end; /* truncated sequence at the end: not typed */
            break;
        }
        if (units + needed > room || end + bytes - start > SDL_TEXTINPUTEVENT_TEXT_SIZE - 1)
            break;
        end += bytes;
        units += needed;
    }
    if (end == start) {
        if (swkbd.delivered >= swkbd.length)
            swkbd.length = swkbd.delivered = 0;
        return 0; /* otherwise a surrogate pair waits for two free slots */
    }
    SDL_zerop(event);
    event->text.type = SDL_TEXTINPUT;
    event->text.timestamp = SDL_GetTicks();
    SDL_Window *window = SDL_GetKeyboardFocus();
    event->text.windowID = window ? SDL_GetWindowID(window) : 0;
    memcpy(event->text.text, swkbd.text + start, end - start);
    swkbd.delivered = end;
    swkbd.stall_drains = 0;
    if (swkbd.delivered == swkbd.length)
        swkbd.length = swkbd.delivered = 0;
    return 1;
}

/* Runs when SDL_PollEvent has nothing left; returns its result for the same call. */
static int swkbd_after_drain(SDL_Event *event)
{
    if (!event || stopping || swkbd.disabled)
        return 0;
    Handle self = threadGetCurHandle();
    if (!swkbd.thread)
        swkbd.thread = self;
    else if (self != swkbd.thread)
        return 0;
    if (!swkbd_resolve())
        return 0;

    MonoBoolean writing = 0;
    mono_field_static_get_value(swkbd.input_vtable, swkbd.writing_text, &writing);
    if (writing) {
        swkbd.off_drains = 0;
    } else if (++swkbd.off_drains >= NX_SWKBD_REARM_DRAINS) {
        swkbd.off_drains = NX_SWKBD_REARM_DRAINS;
        swkbd.focus_used = false;
        if (swkbd.length) {
            io_debugf("NX_SWKBD dropped %zu undelivered bytes: the text box closed",
                swkbd.length - swkbd.delivered);
            swkbd.length = swkbd.delivered = 0;
        }
    }
    if (swkbd.length)
        return swkbd_deliver(event);
    if (!writing || swkbd.focus_used)
        return 0;
    swkbd.focus_used = true;
    const char *screen = swkbd_always_on_screen();
    if (screen) {
        io_debugf("NX_SWKBD not opened: %s keeps its filter box active", screen);
        return 0;
    }
    swkbd_show();
    return swkbd.length ? swkbd_deliver(event) : 0;
}
#else
static int swkbd_after_drain(SDL_Event *event)
{
    (void)event;
    return 0;
}
#endif

/* These APIs run on the game/video thread, never the input sampler. The
 * linker also wraps function addresses returned by the static dl-shims.
 * Record every completed call while registered, including outside Tick.
 * Local start ticks preserve inclusive accounting if a callback reenters.
 * Poll is native polling/pumping only, not managed event dispatch; swap is
 * the complete presentation call, including CPU work and any waiting.
 */
int SDLCALL __wrap_SDL_PollEvent(SDL_Event *event)
{
#if defined(MONO_NX_PHASE_TIMING)
    if (!registered || stopping)
        return __real_SDL_PollEvent(event);
    uint64_t begin = armGetSystemTick();
#endif
    int result = __real_SDL_PollEvent(event);
#if defined(MONO_NX_PHASE_TIMING)
    record_phase(&poll_phase, begin, armGetSystemTick());
#endif
#if defined(MONO_NX_PERF_EXTRA)
    extra_poll_event(event, result);
#endif
    return result ? result : swkbd_after_drain(event);
}

void __wrap_FNA3D_SwapBuffers(FNA3D_Device *device,
    FNA3D_Rect *sourceRectangle, FNA3D_Rect *destinationRectangle,
    void *overrideWindowHandle)
{
#if defined(MONO_NX_PHASE_TIMING)
    if (!registered || stopping) {
        __real_FNA3D_SwapBuffers(device, sourceRectangle, destinationRectangle,
            overrideWindowHandle);
        return;
    }
    uint64_t begin = armGetSystemTick();
#if defined(MONO_NX_GPU_TIMING)
    nx_gpu_frame_end();
#endif
#endif
#if defined(MONO_NX_PERF_EXTRA)
    const bool capture = extra.enabled;
    if (capture) {
        ++extra.full;
        extra.pending = false;
        extra_in_fna_swap = true;
    }
#endif
    __real_FNA3D_SwapBuffers(device, sourceRectangle, destinationRectangle,
        overrideWindowHandle);
#if defined(MONO_NX_PERF_EXTRA)
    if (capture)
        extra_in_fna_swap = false;
#endif
#if defined(MONO_NX_PHASE_TIMING)
#if defined(MONO_NX_GPU_TIMING)
    nx_gpu_frame_begin();
#endif
    record_phase(&swap_phase, begin, armGetSystemTick());
#endif
#if defined(MONO_NX_PERF_EXTRA)
    if (capture)
        extra_report(armGetSystemTick(), NULL);
#endif
}

/* Matches managed static byte GetButton(IntPtr controller, int button). */
static uint8_t get_button(SDL_GameController *controller, int button)
{
    if (worker_running && controller && button >= 0 &&
        button < SDL_CONTROLLER_BUTTON_MAX) {
        SDL_Joystick *joystick = SDL_GameControllerGetJoystick(controller);
        SDL_JoystickID instance = joystick ? SDL_JoystickInstanceID(joystick) : -1;
        if (instance >= 0 && instance < NX_INPUT_CONTROLLERS) {
            const char *name = SDL_JoystickName(joystick);
            NxPadSlot *slot = &slots[instance];
            if (name && strcmp(name, "Switch Controller") == 0 &&
                slot->snapshot_ready && slot->snapshot_supported) {
                SDL_GameControllerButtonBind bind = SDL_GameControllerGetBindForButton(
                    controller, (SDL_GameControllerButton)button);
                if (bind.bindType == SDL_CONTROLLER_BINDTYPE_BUTTON &&
                    bind.value.button >= 0 && bind.value.button < NX_INPUT_RAW_BUTTONS) {
#if defined(MONO_NX_PHASE_TIMING)
                    if (instance == 0 && bind.value.button == 10)
                        plus_read = true;
#endif
                    return (uint8_t)((slot->latch.presented >> bind.value.button) & 1u);
                }
            }
        }
    }
    /* Unsupported devices, axes/hats, or initialization failures retain SDL's
     * real behavior. Do not alter any of FNA's other joystick/state APIs.
     */
    return SDL_GameControllerGetButton(controller, (SDL_GameControllerButton)button);
}

#if defined(MONO_NX_SDL_BUTTON_WRAP)
/* tModLoader's FNA reads buttons with SDL_GameControllerGetButton and never calls the
 * InputDiagnostics hooks, so begin_update and its Plus+Minus combo never run there.
 * Linked with -Wl,--wrap=SDL_GameControllerGetButton, this runs the same combo on SDL's
 * state: once Plus and Minus are both held the game sees neither until both are released,
 * and each combo toggles the FPS display once. FNA polls on the game thread, which
 * toggle_fps_display needs. If the hooks run (vanilla), begin_update owns the combo.
 */
extern __typeof__(SDL_GameControllerGetButton) __real_SDL_GameControllerGetButton;

Uint8 SDLCALL __wrap_SDL_GameControllerGetButton(SDL_GameController *controller,
    SDL_GameControllerButton button)
{
    Uint8 pressed = __real_SDL_GameControllerGetButton(controller, button);
    if (worker_running ||
        (button != SDL_CONTROLLER_BUTTON_START && button != SDL_CONTROLLER_BUTTON_BACK))
        return pressed;
    SDL_Joystick *joystick = SDL_GameControllerGetJoystick(controller);
    SDL_JoystickID instance = joystick ? SDL_JoystickInstanceID(joystick) : -1;
    if (instance < 0 || instance >= NX_INPUT_CONTROLLERS)
        return pressed;
    NxPadSlot *slot = &slots[instance];
    bool plus = __real_SDL_GameControllerGetButton(controller, SDL_CONTROLLER_BUTTON_START) != 0;
    bool minus = __real_SDL_GameControllerGetButton(controller, SDL_CONTROLLER_BUTTON_BACK) != 0;
    if (plus && minus) {
        if (!slot->fps_combo) {
            slot->fps_combo = true;
            toggle_fps_display();
        }
    } else if (!plus && !minus) {
        slot->fps_combo = false;
    }
    return slot->fps_combo ? 0 : pressed;
}
#endif

void nx_input_register(void)
{
    if (registered)
        return;
    registered = true;
    mutexInit(&input_lock);
    /* tModLoader builds never reach ensure_worker, so the driver settings are logged here. */
    io_debugf("%s", nx_env_summary);
#if defined(MONO_NX_PHASE_TIMING)
    start_tick = report_tick = armGetSystemTick();
    tick_frequency = armGetSystemTickFreq();
    tick_phase.first = update_phase.first = draw_phase.first = UINT64_MAX;
    poll_phase.first = swap_phase.first = UINT64_MAX;
#endif
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::BeginTick", (const void *)begin_tick);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::EndTick", (const void *)end_tick);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::BeginUpdate", (const void *)begin_update);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::EndUpdate", (const void *)end_update);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::BeginDraw", (const void *)begin_draw);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::EndDraw", (const void *)end_draw);
    mono_add_internal_call("Terraria.NxInputDiag.InputDiagnostics::GetButton", (const void *)get_button);
#if defined(MONO_NX_PERF_EXTRA)
    mono_add_internal_call("Terraria.Main::_NXPerfExtraMode", (const void *)extra_set_mode);
    mono_add_internal_call("Terraria.Main::_NXPerfPresentExtra", (const void *)extra_present);
#endif
#if defined(MONO_NX_PHASE_TIMING)
    io_debugf("NX_INPUT internal calls registered; NX_PHASE every 5s (count=window/total; first=-1 means not reached; poll/swap=native inclusive wall time, may overlap Tick)");
#endif
}

void nx_input_shutdown(void)
{
    if (!registered)
        return;
#if defined(MONO_NX_PERF_EXTRA)
    extra_set_mode(0);
#endif
    mutexLock(&input_lock);
    stopping = true;
    mutexUnlock(&input_lock);
    if (worker_running) {
        Result rc = threadWaitForExit(&input_thread);
        if (R_FAILED(rc)) {
            io_debugf("NX_INPUT threadWaitForExit failed: 0x%08x", (unsigned)rc);
            return; /* Never free a thread whose exit was not verified. */
        }
        worker_running = false;
        rc = threadClose(&input_thread);
        if (R_FAILED(rc))
            io_debugf("NX_INPUT threadClose failed: 0x%08x", (unsigned)rc);
    }
#if defined(MONO_NX_PHASE_TIMING)
    report_phases(armGetSystemTick(), true);
#endif
}
