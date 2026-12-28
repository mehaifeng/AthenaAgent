# Third-party notices — bundled assets

This file covers third-party **assets that are copied into the repository and shipped inside
the application binary**. Code dependencies are consumed as NuGet packages and carry their own
licence metadata inside each package; they are not restated here.

## GNOME Icon Development Kit (Icon Library)

- **Used for:** application UI symbolic icons (`Styles/GnomeIcons.axaml`, generated from
  `Scripts/gnome-icons.manifest` by `Scripts/generate-gnome-icons.py` + `Scripts/bake-svg-strokes.cs`,
  plus the Libadwaita-derived `Controls/SidebarToggleIcon.axaml`).
- **Upstream:** GNOME Icon Development Kit / Icon Library (`org.gnome.design.IconLibrary`)
- **Authors:** Jakub Steiner & GNOME Design Team
- **Licence:** Creative Commons Zero v1.0 Universal (CC0 1.0 Public Domain Dedication) —
  https://creativecommons.org/publicdomain/zero/1.0/

The 16×16 stroke-based symbolic SVGs are compiled at build time into unified EvenOdd (`F0`)
`StreamGeometry` outlines via SkiaSharp so Avalonia `PathIcon` renders each icon in a single draw
call with ambient `Foreground` inheritance.

**Brand marks.** `AthenaIconGithub` in `Styles/AppIcons.axaml` uses the GitHub Octocat mark
(originally distributed under CC0 as `cib-github`), which remains a trademark of GitHub, Inc. It is
used solely to label a link to this project's GitHub repository. Do not reuse brand marks for
anything other than referring to the product they depict.

## Chromium Embedded Framework (CEF)

- **Used for:** the built-in desktop browser engine staged into `BrowserRuntime/` (macOS `Chromium Embedded Framework.framework` + `Athena Helper*.app`, Windows `libcef.dll`, Linux `libcef.so`), driven through our in-process C ABI bridge (`Native/CefBridge/`).
- **Upstream:** https://bitbucket.org/chromiumembedded/cef · https://www.chromium.org/
- **Licence:** BSD 3-Clause License (CEF) and Chromium / third-party open-source licences. The full upstream CEF licence text is staged alongside every distribution as `BrowserRuntime/CEF-LICENSE.txt`.

## models.dev (Built-in Model Metadata Catalog)

- **Used for:** the bundled local model metadata catalog (`Assets/ModelMetadata/model-catalog.json`), generated at build/release time by `Tools/ModelMetadataBuilder` (deduplicated canonical specs with selective gap-filling and local `overrides.json`).
- **Upstream:** https://models.dev · https://github.com/anomalyco/models.dev
- **Licence:** MIT License

## Athena's own artwork

The owl mark (`AthenaIconSubAgentsOwl` in `Styles/AppIcons.axaml`), the application icons under
`Assets/`, and the pet sprites are Athena's own and are covered by this repository's licence.
