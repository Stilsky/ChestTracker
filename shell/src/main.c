#define _GNU_SOURCE
#include <gtk/gtk.h>
#include <gdk/gdk.h>
#include <webkit2/webkit2.h>
#include <cairo.h>
#include <gio/gio.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <unistd.h>

#ifdef HAVE_AYATANA_APPINDICATOR
#include <libayatana-appindicator/app-indicator.h>
#elif defined(HAVE_LEGACY_APPINDICATOR)
#include <libappindicator/app-indicator.h>
#endif

#ifdef HAVE_GTK_LAYER_SHELL
#include <gtk-layer-shell/gtk-layer-shell.h>
#include <gdk/gdkwayland.h>
#endif

#ifdef HAVE_X11_SHAPE
#include <gdk/gdkx.h>
#include <X11/Xlib.h>
#include <X11/extensions/shape.h>
#endif

typedef struct {
    int port;
    GPid backend_pid;
    gboolean backend_ready;
    volatile gboolean shutting_down;

    GtkWidget *dashboard_win;
    WebKitWebView *dashboard_view;

    GtkWidget *overlay_win;
    WebKitWebView *overlay_view;
    gboolean overlay_visible;
    gboolean overlay_locked;
    gboolean use_wayland_layer_shell;
    gboolean is_x11;

    int overlay_x;
    int overlay_y;
    gboolean dragging;
    double drag_grab_x;
    double drag_grab_y;

    AppIndicator *indicator;
    GtkWidget *menu_show_overlay;
    GtkWidget *menu_toggle_drag;
    gboolean updating_menu;
} AppState;

static AppState g_app = {
    .port = 17432,
    .backend_pid = 0,
    .backend_ready = FALSE,
    .shutting_down = FALSE,
    .overlay_visible = TRUE,
    .overlay_locked = TRUE,
    .overlay_x = 24,
    .overlay_y = 24,
};

static void apply_overlay_input_passthrough(void);

/* ---------------- Backend HTTP helpers (127.0.0.1 only) ---------------- */

static gboolean backend_is_healthy(int port) {
    GSocketClient *client = g_socket_client_new();
    g_socket_client_set_timeout(client, 1);
    GSocketConnection *conn = g_socket_client_connect_to_host(client, "127.0.0.1", (guint16)port, NULL, NULL);
    g_object_unref(client);
    if (!conn) return FALSE;
    g_object_unref(conn);
    return TRUE;
}

static void backend_put_overlay_json(const char *json_body) {
    GSocketClient *client = g_socket_client_new();
    g_socket_client_set_timeout(client, 2);
    GSocketConnection *conn = g_socket_client_connect_to_host(client, "127.0.0.1", (guint16)g_app.port, NULL, NULL);
    g_object_unref(client);
    if (!conn) return;

    char *req = g_strdup_printf(
        "PUT /api/overlay HTTP/1.0\r\n"
        "Host: 127.0.0.1:%d\r\n"
        "Content-Type: application/json\r\n"
        "Content-Length: %zu\r\n"
        "Connection: close\r\n\r\n%s",
        g_app.port, strlen(json_body), json_body);

    GOutputStream *out = g_io_stream_get_output_stream(G_IO_STREAM(conn));
    if (g_output_stream_write_all(out, req, strlen(req), NULL, NULL, NULL)) {
        /* Wait for server response before closing socket so Kestrel completes the PUT and broadcasts SSE */
        GInputStream *in = g_io_stream_get_input_stream(G_IO_STREAM(conn));
        char buf[256];
        g_input_stream_read(in, buf, sizeof(buf), NULL, NULL);
    }
    g_free(req);
    g_object_unref(conn);
}

typedef struct {
    gboolean has_visible;
    gboolean visible;
    gboolean has_locked;
    gboolean locked;
} SyncUpdate;

static gboolean apply_sync_update_on_main(gpointer user_data) {
    SyncUpdate *u = (SyncUpdate *)user_data;
    g_app.updating_menu = TRUE;

    if (u->has_visible) {
        gboolean changed = (u->visible != g_app.overlay_visible);
        g_app.overlay_visible = u->visible;
        if (changed && g_app.overlay_win) {
            if (g_app.overlay_visible) {
                gtk_widget_show_all(g_app.overlay_win);
                apply_overlay_input_passthrough();
            } else {
                gtk_widget_hide(g_app.overlay_win);
            }
        }
        if (g_app.menu_show_overlay) {
            gtk_check_menu_item_set_active(GTK_CHECK_MENU_ITEM(g_app.menu_show_overlay), g_app.overlay_visible);
        }
    }

    if (u->has_locked) {
        gboolean changed = (u->locked != g_app.overlay_locked);
        g_app.overlay_locked = u->locked;
        if (g_app.overlay_locked) {
            g_app.dragging = FALSE;
        }
        if (changed) {
            apply_overlay_input_passthrough();
        }
        if (g_app.menu_toggle_drag) {
            gtk_check_menu_item_set_active(GTK_CHECK_MENU_ITEM(g_app.menu_toggle_drag), !g_app.overlay_locked);
        }
    }

    g_app.updating_menu = FALSE;
    g_free(u);
    return G_SOURCE_REMOVE;
}

/* Background SSE thread (HTTP/1.0 avoids chunked transfer encoding so lines never split) */
static gpointer sse_sync_thread(gpointer data) {
    (void)data;
    while (!g_app.shutting_down) {
        GSocketClient *client = g_socket_client_new();
        g_socket_client_set_timeout(client, 30);
        GSocketConnection *conn = g_socket_client_connect_to_host(client, "127.0.0.1", (guint16)g_app.port, NULL, NULL);
        g_object_unref(client);
        if (!conn) {
            g_usleep(500000);
            continue;
        }

        char *req = g_strdup_printf(
            "GET /api/events HTTP/1.0\r\n"
            "Host: 127.0.0.1:%d\r\n"
            "Accept: text/event-stream\r\n\r\n",
            g_app.port);
        GOutputStream *out = g_io_stream_get_output_stream(G_IO_STREAM(conn));
        gboolean ok = g_output_stream_write_all(out, req, strlen(req), NULL, NULL, NULL);
        g_free(req);

        if (ok) {
            GInputStream *in = g_io_stream_get_input_stream(G_IO_STREAM(conn));
            GDataInputStream *din = g_data_input_stream_new(in);
            while (!g_app.shutting_down) {
                gsize len = 0;
                char *line = g_data_input_stream_read_line(din, &len, NULL, NULL);
                if (!line) break;
                if (g_str_has_prefix(line, "data: ")) {
                    const char *ov = strstr(line, "\"overlay\":{");
                    if (ov) {
                        SyncUpdate *u = g_new0(SyncUpdate, 1);
                        const char *vis = strstr(ov, "\"visible\":");
                        if (vis) {
                            u->has_visible = TRUE;
                            u->visible = (strncmp(vis + 10, "true", 4) == 0);
                        }
                        const char *lck = strstr(ov, "\"locked\":");
                        if (lck) {
                            u->has_locked = TRUE;
                            u->locked = (strncmp(lck + 9, "true", 4) == 0);
                        }
                        if (u->has_visible || u->has_locked) {
                            g_idle_add(apply_sync_update_on_main, u);
                        } else {
                            g_free(u);
                        }
                    }
                }
                g_free(line);
            }
            g_object_unref(din);
        }

        g_object_unref(conn);
        if (!g_app.shutting_down) g_usleep(500000);
    }
    return NULL;
}

/* ---------------- Overlay transparency & click-through ---------------- */

static gboolean on_overlay_draw(GtkWidget *widget, cairo_t *cr, gpointer data) {
    cairo_save(cr);
    cairo_set_source_rgba(cr, 0.0, 0.0, 0.0, 0.0);
    cairo_set_operator(cr, CAIRO_OPERATOR_SOURCE);
    cairo_paint(cr);
    cairo_restore(cr);
    return FALSE;
}

static void apply_overlay_input_passthrough(void) {
    if (!g_app.overlay_win) return;
    GdkWindow *gdk_win = gtk_widget_get_window(g_app.overlay_win);
    if (!gdk_win) return;

    if (g_app.overlay_locked) {
        cairo_region_t *empty = cairo_region_create();
        gdk_window_input_shape_combine_region(gdk_win, empty, 0, 0);
        cairo_region_destroy(empty);

#ifdef HAVE_X11_SHAPE
        if (g_app.is_x11) {
            Display *xdisp = GDK_WINDOW_XDISPLAY(gdk_win);
            Window xid = GDK_WINDOW_XID(gdk_win);
            XShapeCombineRectangles(xdisp, xid, ShapeInput, 0, 0, NULL, 0, ShapeSet, YXBanded);
            XFlush(xdisp);
        }
#endif
#ifdef HAVE_GTK_LAYER_SHELL
        if (g_app.use_wayland_layer_shell) {
            gtk_layer_set_keyboard_mode(GTK_WINDOW(g_app.overlay_win), GTK_LAYER_SHELL_KEYBOARD_MODE_NONE);
        }
#endif
        gtk_window_set_accept_focus(GTK_WINDOW(g_app.overlay_win), FALSE);
    } else {
        gdk_window_input_shape_combine_region(gdk_win, NULL, 0, 0);

#ifdef HAVE_X11_SHAPE
        if (g_app.is_x11) {
            Display *xdisp = GDK_WINDOW_XDISPLAY(gdk_win);
            Window xid = GDK_WINDOW_XID(gdk_win);
            XShapeCombineMask(xdisp, xid, ShapeInput, 0, 0, None, ShapeSet);
            XFlush(xdisp);
        }
#endif
#ifdef HAVE_GTK_LAYER_SHELL
        if (g_app.use_wayland_layer_shell) {
            gtk_layer_set_keyboard_mode(GTK_WINDOW(g_app.overlay_win), GTK_LAYER_SHELL_KEYBOARD_MODE_ON_DEMAND);
        }
#endif
        gtk_window_set_accept_focus(GTK_WINDOW(g_app.overlay_win), TRUE);
    }
}

static void on_overlay_realize(GtkWidget *widget, gpointer data) {
    apply_overlay_input_passthrough();
}

static gboolean on_overlay_button_press(GtkWidget *widget, GdkEventButton *ev, gpointer data) {
    if (g_app.overlay_locked || ev->button != 1) return FALSE;

    if (g_app.use_wayland_layer_shell) {
        /* Wayland reports surface-local coordinates: store grab point inside the surface */
        g_app.dragging = TRUE;
        g_app.drag_grab_x = ev->x;
        g_app.drag_grab_y = ev->y;
        return TRUE;
    } else {
        gtk_window_begin_move_drag(GTK_WINDOW(g_app.overlay_win), (gint)ev->button,
                                   (gint)ev->x_root, (gint)ev->y_root, ev->time);
        return TRUE;
    }
}

static gboolean on_overlay_motion(GtkWidget *widget, GdkEventMotion *ev, gpointer data) {
    if (!g_app.dragging || !g_app.use_wayland_layer_shell) return FALSE;
#ifdef HAVE_GTK_LAYER_SHELL
    /* Incremental surface-local delta prevents Wayland coordinate feedback oscillation */
    int dx = (int)(ev->x - g_app.drag_grab_x);
    int dy = (int)(ev->y - g_app.drag_grab_y);
    if (dx == 0 && dy == 0) return TRUE;

    int nx = g_app.overlay_x + dx;
    int ny = g_app.overlay_y + dy;
    if (nx < 0) nx = 0;
    if (ny < 0) ny = 0;

    g_app.overlay_x = nx;
    g_app.overlay_y = ny;
    gtk_layer_set_margin(GTK_WINDOW(g_app.overlay_win), GTK_LAYER_SHELL_EDGE_LEFT, nx);
    gtk_layer_set_margin(GTK_WINDOW(g_app.overlay_win), GTK_LAYER_SHELL_EDGE_TOP, ny);
#endif
    return TRUE;
}

static gboolean on_overlay_button_release(GtkWidget *widget, GdkEventButton *ev, gpointer data) {
    if (!g_app.dragging) return FALSE;
    g_app.dragging = FALSE;
    char *json = g_strdup_printf("{\"x\":%d,\"y\":%d}", g_app.overlay_x, g_app.overlay_y);
    backend_put_overlay_json(json);
    g_free(json);
    return TRUE;
}

static gboolean on_overlay_configure(GtkWidget *widget, GdkEventConfigure *ev, gpointer data) {
    if (!g_app.use_wayland_layer_shell && !g_app.overlay_locked) {
        g_app.overlay_x = ev->x;
        g_app.overlay_y = ev->y;
    }
    return FALSE;
}

static void create_overlay_window(void) {
    GtkWidget *win = gtk_window_new(GTK_WINDOW_TOPLEVEL);
    gtk_window_set_title(GTK_WINDOW(win), "ChestTracker Overlay");
    gtk_window_set_decorated(GTK_WINDOW(win), FALSE);
    gtk_window_set_resizable(GTK_WINDOW(win), FALSE);
    gtk_window_set_default_size(GTK_WINDOW(win), 320, 340);
    gtk_window_set_skip_taskbar_hint(GTK_WINDOW(win), TRUE);
    gtk_window_set_skip_pager_hint(GTK_WINDOW(win), TRUE);
    gtk_window_set_accept_focus(GTK_WINDOW(win), FALSE);
    gtk_widget_set_app_paintable(win, TRUE);

    GdkScreen *screen = gtk_widget_get_screen(win);
    GdkVisual *visual = gdk_screen_get_rgba_visual(screen);
    if (visual && gdk_screen_is_composited(screen)) {
        gtk_widget_set_visual(win, visual);
    }

    GdkDisplay *display = gdk_display_get_default();
#ifdef HAVE_GTK_LAYER_SHELL
    if (GDK_IS_WAYLAND_DISPLAY(display) && gtk_layer_is_supported()) {
        g_app.use_wayland_layer_shell = TRUE;
        gtk_layer_init_for_window(GTK_WINDOW(win));
        gtk_layer_set_layer(GTK_WINDOW(win), GTK_LAYER_SHELL_LAYER_OVERLAY);
        gtk_layer_set_namespace(GTK_WINDOW(win), "chesttracker-overlay");
        gtk_layer_set_keyboard_mode(GTK_WINDOW(win), GTK_LAYER_SHELL_KEYBOARD_MODE_NONE);
        gtk_layer_set_anchor(GTK_WINDOW(win), GTK_LAYER_SHELL_EDGE_TOP, TRUE);
        gtk_layer_set_anchor(GTK_WINDOW(win), GTK_LAYER_SHELL_EDGE_LEFT, TRUE);
        gtk_layer_set_margin(GTK_WINDOW(win), GTK_LAYER_SHELL_EDGE_LEFT, g_app.overlay_x);
        gtk_layer_set_margin(GTK_WINDOW(win), GTK_LAYER_SHELL_EDGE_TOP, g_app.overlay_y);
        g_print("[Shell] Overlay using Wayland wlr-layer-shell (overlay layer)\n");
    }
#endif

    if (!g_app.use_wayland_layer_shell) {
#ifdef HAVE_X11_SHAPE
        if (GDK_IS_X11_DISPLAY(display)) {
            g_app.is_x11 = TRUE;
            g_print("[Shell] Overlay using X11 ARGB transparent window + XShape click-through\n");
        } else {
            g_print("[Shell] Overlay using fallback floating transparent window\n");
        }
#endif
        gtk_window_set_keep_above(GTK_WINDOW(win), TRUE);
        gtk_window_stick(GTK_WINDOW(win));
        gtk_window_set_type_hint(GTK_WINDOW(win), GDK_WINDOW_TYPE_HINT_UTILITY);
        gtk_window_move(GTK_WINDOW(win), g_app.overlay_x, g_app.overlay_y);
    }

    WebKitWebView *webview = WEBKIT_WEB_VIEW(webkit_web_view_new());
    GdkRGBA transparent = {0.0, 0.0, 0.0, 0.0};
    webkit_web_view_set_background_color(webview, &transparent);
    WebKitSettings *settings = webkit_web_view_get_settings(webview);
    webkit_settings_set_enable_developer_extras(settings, FALSE);
    webkit_settings_set_hardware_acceleration_policy(settings, WEBKIT_HARDWARE_ACCELERATION_POLICY_ON_DEMAND);

    gtk_container_add(GTK_CONTAINER(win), GTK_WIDGET(webview));

    /* Connect drag events ONLY to webview so they never double-fire on Wayland */
    gtk_widget_add_events(GTK_WIDGET(webview), GDK_BUTTON_PRESS_MASK | GDK_BUTTON_RELEASE_MASK | GDK_POINTER_MOTION_MASK);
    g_signal_connect(GTK_WIDGET(webview), "button-press-event", G_CALLBACK(on_overlay_button_press), NULL);
    g_signal_connect(GTK_WIDGET(webview), "motion-notify-event", G_CALLBACK(on_overlay_motion), NULL);
    g_signal_connect(GTK_WIDGET(webview), "button-release-event", G_CALLBACK(on_overlay_button_release), NULL);

    g_signal_connect(win, "draw", G_CALLBACK(on_overlay_draw), NULL);
    g_signal_connect(win, "realize", G_CALLBACK(on_overlay_realize), NULL);
    g_signal_connect(win, "configure-event", G_CALLBACK(on_overlay_configure), NULL);
    g_signal_connect(win, "delete-event", G_CALLBACK(gtk_widget_hide_on_delete), NULL);

    g_app.overlay_win = win;
    g_app.overlay_view = webview;
}

/* ---------------- Dashboard window ---------------- */

static gboolean on_dashboard_delete(GtkWidget *widget, GdkEvent *ev, gpointer data) {
    /* Closing stays in system tray (only Quit from tray exits) */
    gtk_widget_hide(widget);
    return TRUE;
}

static gboolean on_dashboard_window_state(GtkWidget *widget, GdkEventWindowState *ev, gpointer data) {
    /* Minimizing hides directly to system tray instead of staying minimized on taskbar */
    if ((ev->changed_mask & GDK_WINDOW_STATE_ICONIFIED) &&
        (ev->new_window_state & GDK_WINDOW_STATE_ICONIFIED)) {
        gtk_window_deiconify(GTK_WINDOW(widget));
        gtk_widget_hide(widget);
    }
    return FALSE;
}

static void open_dashboard_url(const char *path) {
    if (!g_app.dashboard_win) {
        GtkWidget *win = gtk_window_new(GTK_WINDOW_TOPLEVEL);
        gtk_window_set_title(GTK_WINDOW(win), "ChestTracker | My Stats");
        gtk_window_set_default_size(GTK_WINDOW(win), 1240, 860);
        gtk_window_set_position(GTK_WINDOW(win), GTK_WIN_POS_CENTER);

        WebKitWebView *webview = WEBKIT_WEB_VIEW(webkit_web_view_new());
        GdkRGBA bg = {0.035, 0.035, 0.043, 1.0};
        webkit_web_view_set_background_color(webview, &bg);
        gtk_container_add(GTK_CONTAINER(win), GTK_WIDGET(webview));
        g_signal_connect(win, "delete-event", G_CALLBACK(on_dashboard_delete), NULL);
        g_signal_connect(win, "window-state-event", G_CALLBACK(on_dashboard_window_state), NULL);

        g_app.dashboard_win = win;
        g_app.dashboard_view = webview;
    }

    char *url = g_strdup_printf("http://127.0.0.1:%d%s", g_app.port, path ? path : "/");
    webkit_web_view_load_uri(g_app.dashboard_view, url);
    g_free(url);

    gtk_widget_show_all(g_app.dashboard_win);
    gtk_window_deiconify(GTK_WINDOW(g_app.dashboard_win));
    gtk_window_present(GTK_WINDOW(g_app.dashboard_win));
}

/* ---------------- System Tray (AppIndicator / SNI) ---------------- */

static void on_tray_open_dashboard(GtkMenuItem *item, gpointer data) {
    open_dashboard_url("/");
}

static void on_tray_toggle_overlay(GtkCheckMenuItem *item, gpointer data) {
    if (g_app.updating_menu) return;
    g_app.overlay_visible = gtk_check_menu_item_get_active(item);
    if (g_app.overlay_win) {
        if (g_app.overlay_visible) {
            gtk_widget_show_all(g_app.overlay_win);
            apply_overlay_input_passthrough();
        } else {
            gtk_widget_hide(g_app.overlay_win);
        }
    }
    backend_put_overlay_json(g_app.overlay_visible ? "{\"visible\":true}" : "{\"visible\":false}");
}

static void on_tray_toggle_dragging(GtkCheckMenuItem *item, gpointer data) {
    if (g_app.updating_menu) return;
    gboolean draggable = gtk_check_menu_item_get_active(item);
    g_app.overlay_locked = !draggable;
    if (g_app.overlay_locked) g_app.dragging = FALSE;
    apply_overlay_input_passthrough();
    backend_put_overlay_json(g_app.overlay_locked ? "{\"locked\":true}" : "{\"locked\":false}");
}

static void shutdown_backend(void) {
    g_app.shutting_down = TRUE;
    if (g_app.backend_pid > 0) {
        kill(g_app.backend_pid, SIGTERM);
        for (int i = 0; i < 20; i++) {
            int status = 0;
            if (waitpid(g_app.backend_pid, &status, WNOHANG) != 0) {
                g_app.backend_pid = 0;
                break;
            }
            usleep(100000);
        }
        if (g_app.backend_pid > 0) {
            kill(g_app.backend_pid, SIGKILL);
            waitpid(g_app.backend_pid, NULL, 0);
            g_app.backend_pid = 0;
        }
    }
}

static void on_tray_quit(GtkMenuItem *item, gpointer data) {
    shutdown_backend();
    gtk_main_quit();
}

static void create_tray_icon(const char *icon_dir) {
    const char *icon_name = "chesttracker";
    g_app.indicator = app_indicator_new(
        "chesttracker-linux",
        icon_name,
        APP_INDICATOR_CATEGORY_APPLICATION_STATUS);

    if (icon_dir && g_file_test(icon_dir, G_FILE_TEST_IS_DIR)) {
        app_indicator_set_icon_theme_path(g_app.indicator, icon_dir);
    }
    app_indicator_set_status(g_app.indicator, APP_INDICATOR_STATUS_ACTIVE);
    app_indicator_set_title(g_app.indicator, "ChestTracker");

    GtkWidget *menu = gtk_menu_new();

    GtkWidget *item_dash = gtk_menu_item_new_with_label("Open Dashboard");
    g_signal_connect(item_dash, "activate", G_CALLBACK(on_tray_open_dashboard), NULL);
    gtk_menu_shell_append(GTK_MENU_SHELL(menu), item_dash);

    g_app.menu_show_overlay = gtk_check_menu_item_new_with_label("Show Overlay");
    gtk_check_menu_item_set_active(GTK_CHECK_MENU_ITEM(g_app.menu_show_overlay), g_app.overlay_visible);
    g_signal_connect(g_app.menu_show_overlay, "toggled", G_CALLBACK(on_tray_toggle_overlay), NULL);
    gtk_menu_shell_append(GTK_MENU_SHELL(menu), g_app.menu_show_overlay);

    g_app.menu_toggle_drag = gtk_check_menu_item_new_with_label("Toggle Dragging");
    gtk_check_menu_item_set_active(GTK_CHECK_MENU_ITEM(g_app.menu_toggle_drag), !g_app.overlay_locked);
    g_signal_connect(g_app.menu_toggle_drag, "toggled", G_CALLBACK(on_tray_toggle_dragging), NULL);
    gtk_menu_shell_append(GTK_MENU_SHELL(menu), g_app.menu_toggle_drag);

    gtk_menu_shell_append(GTK_MENU_SHELL(menu), gtk_separator_menu_item_new());

    GtkWidget *item_quit = gtk_menu_item_new_with_label("Quit");
    g_signal_connect(item_quit, "activate", G_CALLBACK(on_tray_quit), NULL);
    gtk_menu_shell_append(GTK_MENU_SHELL(menu), item_quit);

    gtk_widget_show_all(menu);
    app_indicator_set_menu(g_app.indicator, GTK_MENU(menu));
}

/* ---------------- Startup & Backend Spawning ---------------- */

static gboolean poll_backend_ready(gpointer data) {
    if (!backend_is_healthy(g_app.port)) {
        return G_SOURCE_CONTINUE;
    }

    g_app.backend_ready = TRUE;
    g_print("[Shell] Backend ready on http://127.0.0.1:%d\n", g_app.port);

    char *ov_url = g_strdup_printf("http://127.0.0.1:%d/overlay", g_app.port);
    webkit_web_view_load_uri(g_app.overlay_view, ov_url);
    g_free(ov_url);

    if (g_app.overlay_visible) {
        gtk_widget_show_all(g_app.overlay_win);
        apply_overlay_input_passthrough();
    }

    g_thread_new("sse-sync", sse_sync_thread, NULL);
    open_dashboard_url("/");
    return G_SOURCE_REMOVE;
}

static void spawn_backend(const char *exe_dir, int argc, char **argv) {
    const char *override = g_getenv("CHESTTRACKER_BACKEND");
    char *backend_path = override && *override
        ? g_strdup(override)
        : g_build_filename(exe_dir, "chesttracker-backend", NULL);

    if (!g_file_test(backend_path, G_FILE_TEST_IS_EXECUTABLE)) {
        g_printerr("[Shell] Warning: backend binary not found at %s (assuming external backend)\n", backend_path);
        g_free(backend_path);
        return;
    }

    GPtrArray *cmd = g_ptr_array_new();
    g_ptr_array_add(cmd, backend_path);
    for (int i = 1; i < argc; i++) {
        g_ptr_array_add(cmd, argv[i]);
    }
    g_ptr_array_add(cmd, NULL);

    GError *err = NULL;
    if (!g_spawn_async(NULL, (char **)cmd->pdata, NULL, G_SPAWN_DO_NOT_REAP_CHILD,
                       NULL, NULL, &g_app.backend_pid, &err)) {
        g_printerr("[Shell] Failed to spawn backend: %s\n", err ? err->message : "unknown");
        if (err) g_error_free(err);
    } else {
        g_print("[Shell] Started backend PID %d (%s)\n", (int)g_app.backend_pid, backend_path);
    }

    g_ptr_array_free(cmd, TRUE);
    g_free(backend_path);
}

static void handle_signal(int sig) {
    (void)sig;
    shutdown_backend();
    _exit(0);
}

int main(int argc, char **argv) {
    const char *env_port = g_getenv("CHESTTRACKER_PORT");
    if (env_port && atoi(env_port) > 0) g_app.port = atoi(env_port);
    for (int i = 1; i < argc - 1; i++) {
        if (strcmp(argv[i], "--port") == 0) {
            int p = atoi(argv[i + 1]);
            if (p > 0) g_app.port = p;
        }
    }

    signal(SIGINT, handle_signal);
    signal(SIGTERM, handle_signal);

    gtk_init(&argc, &argv);

    char self_path[4096] = {0};
    ssize_t n = readlink("/proc/self/exe", self_path, sizeof(self_path) - 1);
    char *exe_dir = (n > 0) ? g_path_get_dirname(self_path) : g_get_current_dir();
    char *icon_dir = g_build_filename(exe_dir, "..", "share", "icons", "hicolor", "256x256", "apps", NULL);

    spawn_backend(exe_dir, argc, argv);
    create_overlay_window();
    create_tray_icon(icon_dir);

    g_timeout_add(150, poll_backend_ready, NULL);
    gtk_main();

    shutdown_backend();
    g_free(icon_dir);
    g_free(exe_dir);
    return 0;
}
