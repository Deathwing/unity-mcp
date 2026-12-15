# Localization checks

Use `unity_localization` in the Editor to find blank translations, missing keys, changed placeholders and text that may overflow a live layout. A call with `{}` checks current visible labels. Supply translation data to test more than one locale without switching the application language.

```json
{
  "reference": "en",
  "translations": {
    "en": { "resume": "Resume", "score": "Score {0}" },
    "de": { "resume": "Spiel fortsetzen", "score": "Punkte" }
  },
  "bindings": { "resume": "/Canvas/Pause/Resume/Text" }
}
```

This reports the missing score placeholder in German and evaluates both resume labels against the same live control. In place of `translations`, provide `"tables": {"en":"Assets/Locales/Menu_en.asset","de":"Assets/Locales/Menu_de.asset"}` to read existing Unity Localization StringTable assets. The Editor must have the package that owns those assets installed.

- `reference` determines the required keys. Without it, the tool checks the union. Blank and missing translations count as missing. Reference comparisons check names or indexes in simple brace placeholders including formatting suffixes. Complex pluralization, nesting and custom formatters need runtime tests.
- `bindings` maps each translation key to a unique label name or returned path. An ambiguous match is reported. Without bindings a translation table receives coverage checks only.
- Layout uses preferred-size measurements on live uGUI, TextMeshProUGUI and UI Toolkit controls. Overflow is a risk for the current layout. Automatic sizing, shaping, fallback fonts and per-language style changes can affect the final render. The check never assigns a translation to a control.
- Missing primary font glyphs are reported by Unicode code point. A fallback font may still render them. `glyphsUnverified` counts checks the active font API cannot answer. Confirm the final text and geometry with a capture in that locale.
- Provide up to 16 locales, 2,000 entries per locale and 64 bindings. `limit` bounds the example findings, and counts cover all evaluated entries.
