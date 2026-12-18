#include "cef_bridge_platform.h"

#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>

namespace {

std::mutex g_x11_mu;
Display* g_display = nullptr;
Window g_parking_xid = 0;

static std::once_flag g_xinit_flag;

static Display* EnsureDisplay() {
    std::call_once(g_xinit_flag, []() { XInitThreads(); });
    if (!g_display) {
        g_display = XOpenDisplay(nullptr);
    }
    return g_display;
}

static int ToPixels(int32_t dips, double scale) {
    double s = scale > 0 ? scale : 1.0;
    int px = static_cast<int>(std::lround(dips * s));
    return px > 0 ? px : 1;
}

static Window GetX11Parent(Display* dpy, Window w) {
    Window root = 0;
    Window parent = 0;
    Window* children = nullptr;
    unsigned int nchildren = 0;
    if (!XQueryTree(dpy, w, &root, &parent, &children, &nchildren)) {
        return 0;
    }
    if (children) XFree(children);
    return parent;
}

static Window CreateDefaultVisualChildWindow(Display* dpy, Window parent, int x, int y,
                                             unsigned int width, unsigned int height) {
    int screen = DefaultScreen(dpy);
    XWindowAttributes parent_attrs{};
    if (XGetWindowAttributes(dpy, parent, &parent_attrs) && parent_attrs.screen) {
        screen = XScreenNumberOfScreen(parent_attrs.screen);
    }
    // Avalonia's top-level X11Window uses a 32-bit ARGB visual on composited desktops.
    // XCreateSimpleWindow would inherit that 32-bit visual with background_pixel = 0
    // (alpha = 0, punching a transparent hole through MainWindow) and trigger X11 BadMatch
    // when CEF creates its default-visual (24-bit) browser child window underneath.
    // Explicitly specify the screen's default opaque visual/depth along with CWBorderPixel
    // and CWColormap as required by X11 when child depth/visual differ from parent.
    XSetWindowAttributes attrs{};
    attrs.background_pixel = WhitePixel(dpy, screen);
    attrs.border_pixel = BlackPixel(dpy, screen);
    attrs.colormap = DefaultColormap(dpy, screen);
    attrs.bit_gravity = NorthWestGravity;
    return XCreateWindow(
        dpy,
        parent,
        x, y,
        width, height,
        0,
        DefaultDepth(dpy, screen),
        InputOutput,
        DefaultVisual(dpy, screen),
        CWBackPixel | CWBorderPixel | CWColormap | CWBitGravity,
        &attrs);
}

static bool ParsePositiveAsciiDouble(const char* s, double& out) {
    if (!s) return false;
    while (*s == ' ' || *s == '\t' || *s == '\r' || *s == '\n') ++s;
    bool has_digit = false;
    double value = 0.0;
    while (*s >= '0' && *s <= '9') {
        has_digit = true;
        value = value * 10.0 + static_cast<double>(*s - '0');
        ++s;
    }
    if (*s == '.') {
        ++s;
        double frac = 0.1;
        while (*s >= '0' && *s <= '9') {
            has_digit = true;
            value += static_cast<double>(*s - '0') * frac;
            frac *= 0.1;
            ++s;
        }
    }
    if (!has_digit || !std::isfinite(value) || value <= 0.0) return false;
    out = value;
    return true;
}

static double ReadEnvScale(const char* name) {
    const char* raw = std::getenv(name);
    double val = 0.0;
    if (ParsePositiveAsciiDouble(raw, val) && val >= 0.5 && val <= 4.0) {
        return val;
    }
    return 0.0;
}

static uint16_t ReadU16(const unsigned char* p, bool msb) {
    return msb
        ? static_cast<uint16_t>((static_cast<uint16_t>(p[0]) << 8) | p[1])
        : static_cast<uint16_t>((static_cast<uint16_t>(p[1]) << 8) | p[0]);
}

static uint32_t ReadU32(const unsigned char* p, bool msb) {
    return msb
        ? ((static_cast<uint32_t>(p[0]) << 24) | (static_cast<uint32_t>(p[1]) << 16) |
           (static_cast<uint32_t>(p[2]) << 8) | p[3])
        : ((static_cast<uint32_t>(p[3]) << 24) | (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[1]) << 8) | p[0]);
}

static double ReadXftDpiScale(Display* dpy) {
    Window root = DefaultRootWindow(dpy);
    Atom actual_type = None;
    int actual_format = 0;
    unsigned long nitems = 0;
    unsigned long bytes_after = 0;
    unsigned char* prop = nullptr;
    int rc = XGetWindowProperty(
        dpy, root, XA_RESOURCE_MANAGER, 0, 65536, False, AnyPropertyType,
        &actual_type, &actual_format, &nitems, &bytes_after, &prop);
    if (rc != Success || !prop || actual_format != 8 || nitems == 0) {
        if (prop) XFree(prop);
        return 0.0;
    }
    std::string data(reinterpret_cast<const char*>(prop), nitems);
    XFree(prop);

    double scale = 0.0;
    size_t pos = 0;
    while (pos < data.size()) {
        size_t nl = data.find('\n', pos);
        size_t end = nl == std::string::npos ? data.size() : nl;
        std::string line = data.substr(pos, end - pos);
        pos = nl == std::string::npos ? data.size() : nl + 1;

        size_t colon = line.find(':');
        if (colon == std::string::npos) continue;
        size_t kstart = line.find_first_not_of(" \t");
        if (kstart == std::string::npos || kstart >= colon) continue;
        size_t kend = line.find_last_not_of(" \t", colon - 1);
        if (kend == std::string::npos) continue;
        if (line.compare(kstart, kend - kstart + 1, "Xft.dpi") != 0) continue;

        double dpi = 0.0;
        if (ParsePositiveAsciiDouble(line.c_str() + colon + 1, dpi) && dpi >= 48.0 && dpi <= 768.0) {
            scale = std::clamp(dpi / 96.0, 0.5, 4.0);
        }
    }
    return scale;
}

static double ReadXSettingsScale(Display* dpy) {
    Atom sel_atom = XInternAtom(dpy, "_XSETTINGS_S0", True);
    if (sel_atom == None) return 0.0;
    Window owner = XGetSelectionOwner(dpy, sel_atom);
    if (owner == None) return 0.0;
    Atom prop_atom = XInternAtom(dpy, "_XSETTINGS_SETTINGS", True);
    if (prop_atom == None) return 0.0;

    Atom actual_type = None;
    int actual_format = 0;
    unsigned long nitems = 0;
    unsigned long bytes_after = 0;
    unsigned char* prop = nullptr;
    int rc = XGetWindowProperty(
        dpy, owner, prop_atom, 0, 65536, False, AnyPropertyType,
        &actual_type, &actual_format, &nitems, &bytes_after, &prop);
    if (rc != Success || !prop || actual_format != 8 || nitems < 12) {
        if (prop) XFree(prop);
        return 0.0;
    }

    const unsigned char* raw = prop;
    const size_t len = nitems;
    bool msb = raw[0] == 1;
    uint32_t count = ReadU32(raw + 8, msb);
    size_t off = 12;
    double xft_scale = 0.0;
    double gdk_scale = 0.0;
    for (uint32_t i = 0; i < count && off + 4 <= len; ++i) {
        unsigned char stype = raw[off];
        uint16_t nlen = ReadU16(raw + off + 2, msb);
        size_t name_padded = (static_cast<size_t>(nlen) + 3u) & ~static_cast<size_t>(3u);
        if (off + 4 + name_padded + 4 > len) break;
        std::string name(reinterpret_cast<const char*>(raw + off + 4), nlen);
        off += 4 + name_padded + 4;  // header + padded name + last-change-serial
        if (stype == 0) {
            if (off + 4 > len) break;
            int32_t val = static_cast<int32_t>(ReadU32(raw + off, msb));
            off += 4;
            if (name == "Xft/DPI" && val > 0) {
                double dpi = static_cast<double>(val) / 1024.0;
                if (dpi >= 48.0 && dpi <= 768.0) {
                    xft_scale = std::clamp(dpi / 96.0, 0.5, 4.0);
                }
            } else if (name == "Gdk/WindowScalingFactor" && val >= 1 && val <= 4) {
                gdk_scale = static_cast<double>(val);
            }
        } else if (stype == 1) {
            if (off + 4 > len) break;
            uint32_t slen = ReadU32(raw + off, msb);
            size_t str_padded = (static_cast<size_t>(slen) + 3u) & ~static_cast<size_t>(3u);
            if (off + 4 + str_padded > len) break;
            off += 4 + str_padded;
        } else if (stype == 2) {
            if (off + 8 > len) break;
            off += 8;
        } else {
            break;
        }
    }
    XFree(prop);
    return xft_scale > 0.0 ? xft_scale : gdk_scale;
}

}  // namespace

namespace athena_cef {

bool PlatformLoadLibrary(const AthenaCefConfig&, std::string&) { return true; }
void PlatformUnloadLibrary() {}

bool PlatformPrepareInitialize(const AthenaCefConfig&, std::string&) {
    std::call_once(g_xinit_flag, []() { XInitThreads(); });
    return true;
}

void PlatformStartMessagePump(bool) {}
void PlatformStopMessagePump() {}
void PlatformSchedulePumpWork(int64_t) {}
void PlatformDoMessageLoopWork() {}

void PlatformEnsureParkingParent() {
    std::lock_guard<std::mutex> lock(g_x11_mu);
    if (g_parking_xid != 0) return;
    Display* dpy = EnsureDisplay();
    if (!dpy) return;
    Window root = DefaultRootWindow(dpy);
    g_parking_xid = CreateDefaultVisualChildWindow(dpy, root, -10000, -10000, 800, 720);
    // Sync so CEF's separate X11 connection sees g_parking_xid immediately.
    XSync(dpy, False);
}

void PlatformDestroyParkingParent() {
    std::lock_guard<std::mutex> lock(g_x11_mu);
    if (g_display && g_parking_xid != 0) {
        XDestroyWindow(g_display, g_parking_xid);
        g_parking_xid = 0;
        XFlush(g_display);
    }
    if (g_display) {
        XCloseDisplay(g_display);
        g_display = nullptr;
    }
}

int64_t PlatformCreateHostView(int64_t parent_handle) {
    std::lock_guard<std::mutex> lock(g_x11_mu);
    Display* dpy = EnsureDisplay();
    if (!dpy || parent_handle == 0) return 0;
    Window child = CreateDefaultVisualChildWindow(dpy, static_cast<Window>(parent_handle), 0, 0, 1, 1);
    XMapWindow(dpy, child);
    // Sync so Avalonia's and CEF's separate X11 connections see the new XID immediately.
    XSync(dpy, False);
    return static_cast<int64_t>(child);
}

void PlatformDestroyHostView(int64_t view_handle) {
    if (view_handle == 0) return;
    std::lock_guard<std::mutex> lock(g_x11_mu);
    if (!g_display) return;
    XDestroyWindow(g_display, static_cast<Window>(view_handle));
    XFlush(g_display);
}

void PlatformConfigureWindowInfo(cef_window_info_t* info, int64_t parent_handle,
                                 int32_t width, int32_t height, double scale, bool, bool windowless) {
    info->size = sizeof(cef_window_info_t);
    info->runtime_style = CEF_RUNTIME_STYLE_ALLOY;
    info->bounds = {0, 0, ToPixels(width > 0 ? width : 800, scale), ToPixels(height > 0 ? height : 720, scale)};
    if (windowless) {
        info->windowless_rendering_enabled = 1;
        info->parent_window = 0;
        return;
    }
    PlatformEnsureParkingParent();
    info->parent_window = parent_handle != 0
        ? static_cast<cef_window_handle_t>(parent_handle)
        : static_cast<cef_window_handle_t>(g_parking_xid);
}

void PlatformAttachBrowserView(cef_browser_t* browser, int64_t parent_handle,
                               int32_t width, int32_t height, double scale, bool visible) {
    if (!browser) return;
    cef_browser_host_t* host = browser->get_host(browser);
    if (!host) return;
    cef_window_handle_t child = host->get_window_handle(host);
    host->base.release(&host->base);
    if (!child) return;

    PlatformEnsureParkingParent();
    std::lock_guard<std::mutex> lock(g_x11_mu);
    Display* dpy = EnsureDisplay();
    if (!dpy) return;
    Window child_win = static_cast<Window>(child);
    Window target = (parent_handle != 0 && visible) ? static_cast<Window>(parent_handle) : g_parking_xid;
    if (target == 0) return;

    int px_w = ToPixels(width, scale);
    int px_h = ToPixels(height, scale);
    if (target != g_parking_xid) {
        // Match macOS/Windows: trust the Avalonia host container's live X11 pixel geometry once arranged
        // (> 1x1 initial placeholder) so CEF never clips or overflows its host pane on HiDPI/layout races.
        XWindowAttributes target_attrs{};
        if (XGetWindowAttributes(dpy, target, &target_attrs)
            && target_attrs.width > 1 && target_attrs.height > 1) {
            px_w = target_attrs.width;
            px_h = target_attrs.height;
        }
    } else {
        XMoveResizeWindow(dpy, g_parking_xid, -10000, -10000, px_w, px_h);
    }

    Window current_parent = GetX11Parent(dpy, child_win);
    bool reparented = (current_parent != target);
    if (reparented) {
        XReparentWindow(dpy, child_win, target, 0, 0);
    }

    bool needs_resize = true;
    bool already_mapped = false;
    if (!reparented) {
        XWindowAttributes child_attrs{};
        if (XGetWindowAttributes(dpy, child_win, &child_attrs)) {
            needs_resize = (child_attrs.x != 0 || child_attrs.y != 0
                            || child_attrs.width != px_w || child_attrs.height != px_h);
            already_mapped = (child_attrs.map_state != IsUnmapped);
        }
    }
    if (needs_resize) {
        XMoveResizeWindow(dpy, child_win, 0, 0, px_w, px_h);
    }

    bool should_map = (parent_handle != 0 && visible);
    if (should_map) {
        if (reparented || !already_mapped) XMapWindow(dpy, child_win);
    } else {
        if (reparented || already_mapped) XUnmapWindow(dpy, child_win);
    }
    // Sync on reparent/resize so CEF's separate X11 connection observes the updated geometry immediately.
    if (reparented || needs_resize) XSync(dpy, False);
    else XFlush(dpy);
}

void PlatformResizeBrowserView(cef_browser_t* browser, int32_t width, int32_t height,
                               double scale, bool visible) {
    if (!browser) return;
    cef_browser_host_t* host = browser->get_host(browser);
    if (!host) return;
    cef_window_handle_t child = host->get_window_handle(host);
    host->base.release(&host->base);
    if (!child) return;

    std::lock_guard<std::mutex> lock(g_x11_mu);
    Display* dpy = EnsureDisplay();
    if (!dpy) return;
    Window child_win = static_cast<Window>(child);
    int px_w = ToPixels(width, scale);
    int px_h = ToPixels(height, scale);
    Window current_parent = GetX11Parent(dpy, child_win);
    if (current_parent != 0 && current_parent != g_parking_xid) {
        XWindowAttributes parent_attrs{};
        if (XGetWindowAttributes(dpy, current_parent, &parent_attrs)
            && parent_attrs.width > 1 && parent_attrs.height > 1) {
            px_w = parent_attrs.width;
            px_h = parent_attrs.height;
        }
    } else if (current_parent == g_parking_xid && g_parking_xid != 0) {
        XMoveResizeWindow(dpy, g_parking_xid, -10000, -10000, px_w, px_h);
    }
    XMoveResizeWindow(dpy, child_win, 0, 0, px_w, px_h);
    if (visible) XMapWindow(dpy, child_win);
    else XUnmapWindow(dpy, child_win);
    XFlush(dpy);
}

int PlatformCloseNativeView(cef_browser_t*) {
    // Returning 0 (false) from DoClose lets CefBrowserPlatformDelegateNativeLinux::CloseHostWindow
    // invoke CefWindowX11::Close(), which sends WM_DELETE_WINDOW strictly to CEF's own embedded
    // child xwindow_ (never Avalonia's host MainWindow), closes DesktopWindowTreeHostPlatform,
    // destroys xwindow_, and triggers AlloyBrowserHostImpl::WindowDestroyed() -> OnBeforeClose().
    // Calling raw XDestroyWindow from our separate connection while returning 1 skips CefWindowX11::Close()
    // so OnBeforeClose() never fires and the GPU process crashes on the destroyed XID.
    return 0;
}

double PlatformDetectDeviceScaleFactor() {
    // CEF on Linux with multi_threaded_message_loop=1 skips ui::LinuxUiDelegateX11/GtkUi
    // and falls back to 1.0x even on HiDPI/XWayland desktops where Xft.dpi is 144/192.
    // Match Avalonia's X11 scaling (AVALONIA_GLOBAL_SCALE_FACTOR -> Xft.dpi -> XSETTINGS).
    if (double env = ReadEnvScale("AVALONIA_GLOBAL_SCALE_FACTOR"); env > 0.0) {
        return env;
    }
    {
        std::lock_guard<std::mutex> lock(g_x11_mu);
        Display* dpy = EnsureDisplay();
        if (dpy) {
            if (double xft = ReadXftDpiScale(dpy); xft > 0.0) {
                return xft;
            }
            if (double xs = ReadXSettingsScale(dpy); xs > 0.0) {
                return xs;
            }
        }
    }
    if (double qt = ReadEnvScale("QT_SCALE_FACTOR"); qt > 0.0) {
        return qt;
    }
    if (double gdk = ReadEnvScale("GDK_SCALE"); gdk > 0.0) {
        return gdk;
    }
    return 0.0;
}

}  // namespace athena_cef
