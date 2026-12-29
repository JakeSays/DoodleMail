# SPDX-License-Identifier: GPL-3.0-only
# Development shell for NixOS: the .NET SDK plus the native libraries that Avalonia
# and Doodle Mail load at run time.
{ pkgs ? import <nixpkgs> { } }:

let
  runtimeLibs = with pkgs; [
    # Avalonia (Wayland and X11 backends, Skia, HarfBuzz) and fonts
    fontconfig freetype libGL libICE libSM libx11 libxcursor libxext libxi libxrandr
    libxrender libxtst libxkbcommon wayland
    # File dialogs on desktops without a portal
    gtk3 glib
    # Credential storage and desktop notifications
    libsecret libnotify
    # AVIF pictures in messages
    dav1d
  ];
in
pkgs.mkShell {
  packages = [ pkgs.libnotify ];
  LD_LIBRARY_PATH = pkgs.lib.makeLibraryPath runtimeLibs;
}
