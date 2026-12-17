# Crash report dialog — interactive design preview

This static preview compares two proposed layouts for the GlassSettings minidump analysis dialog. It does not change the WinUI application or run a real analysis. The variants share the same simulated stages, operation text and transfer data.

- **A — Step list:** a linear checklist with an animated green check next to completed stages.
- **B — Compact grid:** the same steps in two columns for a shorter dialog.
- Both variants show only one current operation line. There is no action history or second full-width progress bar. Transfer percentage and bytes appear inline when available; an unknown size is shown explicitly.
- The demo includes download, unknown-size and completion scenarios, replay, dark/light themes, keyboard-accessible controls and reduced-motion support. The completion scenario distinguishes skipped native/.NET steps from completed ones.

Run from the repository root:

```bash
python3 -m http.server 4173 --bind 0.0.0.0 --directory GlassSettings/docs/previews/crash-report-dialog
```

Open `http://localhost:4173/` in a local browser. The preview has no dependencies, external assets or network requests. The localized UI strings live in `script.js`; the production WinUI resources are unchanged until a variant is approved.
