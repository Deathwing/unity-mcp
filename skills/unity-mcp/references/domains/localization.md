# Localization (com.unity.localization) — Unity 6

Model: **Locales** (en, de, ja-JP…) + **String Table Collections** (key →
text per locale) + **Asset Table Collections** (key → sprite/audio/font per
locale) + components/APIs that resolve entries for the selected locale.
Tables are Addressables under the hood — the content build matters for
players (see `addressables-and-assets.md`).

## Tools

| Need | Call |
|---|---|
| Install | `manage_packages add {packageId:"com.unity.localization"}` (pulls Addressables) |
| Settings, locales, tables, entries | `run_command` builder file using `UnityEditor.Localization.LocalizationEditorSettings` (`CreateStringTableCollection`, `AddLocale`, `GetStringTableCollection`), `Locale.CreateLocale`, `StringTable.AddEntry`; `reflect get_type` first — the API is large |
| Inspect assets | `manage_scriptable_object get {target:"Assets/Localization/…"}` / `get_object_data` |
| Hook UI text | `manage_gameobject add_component {componentType:"UnityEngine.Localization.Components.LocalizeStringEvent"}` then `manage_ugui {action:"wire_event", target, component:"LocalizeStringEvent", event:"m_UpdateString", targetObject:<text GO>, method:"TextMeshProUGUI.text"}` (persistent, dynamic string listener; works on any component's top-level UnityEvent field — `list_events` shows the exact names) |
| Bulk import/export | CSV / Google Sheets extensions of the package (`run_command` on the CSV extension) |

## Recipe: localize a menu

1. Localization Settings asset (created on first setup), project locales
   (`en` as the source/fallback, then targets); *Specific Locale Selector*
   for tests, system language + PlayerPrefs selector in shipping order.
2. One String Table Collection per area (`UI`, `Dialogue`, `Items`), keys
   that describe meaning (`menu.play`, `menu.quit`) — never use the English
   text as the key.
3. Entries: fill the source locale; mark others for translation. Smart
   Strings (`{0}`, `{count:plural:…}`, `{player.name}`) for variables and
   plurals — enable *Smart* per entry.
4. UI: uGUI/TMP → `LocalizeStringEvent` referencing table+key, update event
   → `TMP_Text.text`. UI Toolkit → Unity 6 data binding with a
   `LocalizedString` binding on the element's `text` (UXML `<Bindings>`), or
   set text from code via `LocalizedString.StringChanged`.
5. Fonts: per-locale font assets via an Asset Table (CJK/Arabic/Thai need
   different fonts and fallback chains); RTL languages need RTL-capable text.
6. Runtime switch: `LocalizationSettings.SelectedLocale = locale` (async
   init: await `LocalizationSettings.InitializationOperation`).

## Verify

1. Data: `run_command` that loops locales × keys of a collection and returns
   missing/empty entries (a missing-translation report).
2. Visual per locale: play mode → set `SelectedLocale` via `run_command` →
   `wait_for` one frame (`Time.frameCount changed`) →
   `camera_capture {view:"game", source:"screen"}`; repeat for the longest
   language (German/Finnish expand 30–40 %) and a CJK locale. Look for
   overflow, clipped text, missing glyph boxes.
3. `ui_interact find_elements {includeText:true}` lists rendered text
   (UI Toolkit Labels; uGUI/TMP text via `get_object_data` on the text
   components) — assert no raw keys (`menu.play`) or English leftovers.
4. `visual_baseline save/check` per locale for key screens.
5. Player builds: Addressables content built with the player
   (`manage_addressables` build or *Build Addressables on Player Build*);
   otherwise tables fail to load only in builds.

## Pitfalls

- Hard-coded strings in code/prefabs bypass the system — grep with
  `find_in_file` for `.text = "` and literals in UI prefabs.
- String concatenation of translated fragments breaks grammar — use one
  Smart String with arguments.
- Layouts sized for English overflow in other languages — auto-size within
  limits or flexible layouts; test the longest locale.
- Initialization is async; reading a table in `Awake` before init returns
  nothing — use the async APIs or events.
- Preload tables used on the first screen (*Preload* flag) to avoid a frame
  of empty text.
- Number/date formatting: use the locale's `CultureInfo` (`Locale.Formatter`),
  not the machine's.
