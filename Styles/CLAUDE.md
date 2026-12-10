# Styles and icons

- **Icons come from GNOME Icon Development Kit (Icon Library, CC0), never from Semi.**
  `Styles/GnomeIcons.axaml` is generated — edit `Scripts/gnome-icons.manifest` and run
  `python3 Scripts/generate-gnome-icons.py`, never the `.axaml` by hand. The compiler uses
  SkiaSharp (`Scripts/bake-svg-strokes.cs`) to expand 16×16 strokes into unified EvenOdd (`F0`)
  `StreamGeometry` outlines pinned to a shared 16×16 zero-coverage canvas frame.
- Views and view models bind only to the semantic `AthenaIcon*` aliases in
  `Styles/AppIcons.axaml`; binding a `GnomeIcon*` key directly defeats the indirection that
  makes the vendor swappable. Dynamic icon choices go through a key string plus
  `ToolIconKeyToGeometryConverter` (see `ToolCallDisplay.IconKey`,
  `WorkspaceFileIcons.ForFileName`).
- A missing `{StaticResource AthenaIconX}` neither fails the build nor throws — it silently
  leaves `PathIcon.Data` null and the icon disappears. `AssertEveryIconResolved` in the
  headless suite catches this on every captured window; do not weaken it.
- Licence and trademark notes: see `Docs/ThirdPartyNotices.md`.
