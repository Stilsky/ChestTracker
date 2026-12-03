cmake_minimum_required(VERSION 3.16)
project(chesttracker_shell C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

find_package(PkgConfig REQUIRED)

pkg_check_modules(GTK3 REQUIRED gtk+-3.0)

# Prefer webkit2gtk-4.1 (Arch Linux default), fallback to webkit2gtk-4.0
pkg_check_modules(WEBKIT webkit2gtk-4.1)
if(NOT WEBKIT_FOUND)
    pkg_check_modules(WEBKIT REQUIRED webkit2gtk-4.0)
endif()

# Prefer libayatana-appindicator3, fallback to legacy appindicator3
pkg_check_modules(APPINDICATOR ayatana-appindicator3-0.1)
if(APPINDICATOR_FOUND)
    add_compile_definitions(HAVE_AYATANA_APPINDICATOR=1)
else()
    pkg_check_modules(APPINDICATOR REQUIRED appindicator3-0.1)
    add_compile_definitions(HAVE_LEGACY_APPINDICATOR=1)
endif()

# Optional Wayland layer-shell support (enabled by default on Linux)
pkg_check_modules(LAYER_SHELL gtk-layer-shell-0)
if(LAYER_SHELL_FOUND)
    add_compile_definitions(HAVE_GTK_LAYER_SHELL=1)
endif()

# Optional X11 XShape support for Xorg click-through
pkg_check_modules(X11 x11 xext)
if(X11_FOUND)
    add_compile_definitions(HAVE_X11_SHAPE=1)
endif()

add_executable(chesttracker-shell src/main.c)

target_include_directories(chesttracker-shell PRIVATE
    ${GTK3_INCLUDE_DIRS}
    ${WEBKIT_INCLUDE_DIRS}
    ${APPINDICATOR_INCLUDE_DIRS}
    ${LAYER_SHELL_INCLUDE_DIRS}
    ${X11_INCLUDE_DIRS}
)

target_link_libraries(chesttracker-shell PRIVATE
    ${GTK3_LIBRARIES}
    ${WEBKIT_LIBRARIES}
    ${APPINDICATOR_LIBRARIES}
    ${LAYER_SHELL_LIBRARIES}
    ${X11_LIBRARIES}
)

target_compile_options(chesttracker-shell PRIVATE
    -Wall -Wextra -Wno-unused-parameter -O2
    ${GTK3_CFLAGS_OTHER}
    ${WEBKIT_CFLAGS_OTHER}
    ${APPINDICATOR_CFLAGS_OTHER}
    ${LAYER_SHELL_CFLAGS_OTHER}
)

install(TARGETS chesttracker-shell RUNTIME DESTINATION bin)
