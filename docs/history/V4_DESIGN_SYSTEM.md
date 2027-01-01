# DupScout 4.0 design system

Goal: the app should feel like a Windows 11 product (calm, spacious, one accent, no jargon on the main path) in Light, Dark and high contrast.
Everything lives in `src/DupScout.App/Themes/Design.xaml` (merged in `App.xaml`; it merges `Styles.xaml`, which keeps the older keys) and `src/DupScout.App/Controls/DesignControls.cs`.

## Colour
No hard-coded colours except the file-category palette on Home. All brushes are Fluent theme resources used with `DynamicResource`, so Light, Dark and high contrast follow Windows:

| Meaning | Resource |
|---|---|
| Page / card / hover / selected | `LayerFillColorDefaultBrush` / `CardBackgroundFillColorDefaultBrush` / `SubtleFillColorSecondaryBrush` / `SubtleFillColorSecondaryBrush` + accent outline |
| Text | `TextFillColorPrimaryBrush`, `...SecondaryBrush`, `...TertiaryBrush`, `AccentTextFillColorPrimaryBrush`, `TextOnAccentFillColorPrimaryBrush` |
| Accent (primary actions, progress, selection) | `AccentFillColorDefaultBrush` (+ Secondary/Tertiary for hover/pressed) |
| Info / success / caution / danger | `SystemFillColorAttention`, `...Success`, `...Caution`, `...Critical` (+ `Background` variants for tints) |
| Lines | `CardStrokeColorDefaultBrush`, `DividerStrokeColorDefaultBrush`, `ControlStrongStrokeColorDefaultBrush` |

Tints (hero background, round icon discs) are the accent brush at 8-14 % opacity, never a second colour.

## Tokens
- Spacing: `Space4/8/12/16/24/32` (double), `Inset8/12/16/24` (Thickness), `PageMargin` = 32,24,32,32. Pages are `MaxWidth` 900-1100, centred.
- Radius: `RadiusSm` 4 (focus ring, small chips), `RadiusMd` 8 (cards, inputs, rows), `RadiusLg` 12 (hero). Buttons use 6.
- Type ramp: caption 12 (`Caption`), body 14 (`BodyStrong`, `BodySecondary`), subtitle 16 (`SubtitleText`), title 20 (`TitleText`), display 28 (`PageTitle`) and 32 (`DisplayText`). Big numbers: 28-44 semibold. Mono (paths): `MonoText`.
- Targets are at least 32 px (buttons 32/36, rail items 38, list rows 44, switch 32); every interactive element has `AutomationProperties.Name` or visible text; custom templates use the `RoundedFocus` focus visual.

## Styles (keys)
- Text: `DisplayText`, `PageTitle`, `TitleText`, `SubtitleText`, `SectionTitle`, `BodyText`, `BodyStrong`, `BodySecondary`, `SecondaryText`, `Caption`, `CaptionText`, `Eyebrow`, `MonoText`, `GlyphText`, `IconText`, `StatValue`.
- Surfaces: `Card` (flat, outlined), `CardRaised` (with a soft shadow), `Surface` (card without padding), `SettingGroup`, `Divider`, `StatusDot`, `InfoBar`/`WarnBar`/`SuccessBar` (old Border bars, kept), `Chip` (old pill, kept).
- Buttons: `PrimaryButton` (accent), `SecondaryButton`, `DangerButton` (outlined, red), `SubtleButton`, `IconButton` (32x32), `LinkButton`, `TileButton` (clickable card).
- Choice: `SegmentedHost` + `SegmentedItem` (RadioButtons as pills), `ChoiceCard` (big radio card with tick), `SwitchCheckBox` (toggle switch), `ListRow` (ListBoxItem with hover / selected indicator), `NavItem` (rail item), `BarProgress` (progress bar).

## Controls (`DupScout.App.Controls`, xmlns `ctl`)
| Control | Properties |
|---|---|
| `Badge` | `Kind` = Neutral / Info / Success / Caution / Danger / Accent, `Glyph`, content |
| `InfoBarControl` | `Severity` (Info / Success / Caution / Danger), `Title`, `Message`, `IsClosable`, `IsOpen`, `ActionContent`, `Closed` event |
| `EmptyState` | `Glyph`, `Title`, `Hint`, `ActionContent` |
| `StatTile` | `Label`, `Value`, `Caption`, `Glyph`, `IsAccent` |
| `PageHeader` | `Title`, `Description`, `Actions` |
| `SectionHeader` | `Title`, `Description`, `Actions` |
| `SettingRow` | `Glyph`, `Title`, `Description`, content = trailing control, `ShowDivider`; put rows in a `Border Style=SettingGroup` |
| `SearchBox` | TextBox with magnifier, `Placeholder`, clear button, Esc clears |
| `Skeleton` | pulsing placeholder (loading) |
| `Spinner` | indeterminate progress ring |
| `ResponsiveGrid` | `MinItemWidth`, `MaxColumns`: equal-width columns that fill the row (use instead of a WrapPanel of fixed-width cards) |

Shared resource keys used by other pages (`Card`, `PageTitle`, `SectionTitle`, `SecondaryText`, `CaptionText`, `StatValue`, `IconText`, `SubtleButton`, `TileButton`, `Chip`, `InfoBar`, `WarnBar`, `SuccessBar`, `PageScroll`, `NavItem`, `RoundedFocus`, `BoolToVis`, `IconFont`, and `Controls/SharedResources.xaml` `R*`) were not renamed or removed.

## Shell
Rail: Home, Scan, Results, Photos, Find copies, Review folder, History; footer: AI models, Settings. Shortcuts: Ctrl+B collapse (the rail also collapses below 1040 px, icons + tooltips), Ctrl+1..9 rail items in order, Ctrl+N Scan. A running scan shows a chip above the footer (title, step, overall percent, bar; collapsed: ring + percent) that opens the progress view. Status bar: scan status, ffmpeg dot, AI device dot, Offline badge.
Navigation rules are in `Shell/Logic/NavMap.cs` (pure, unit-tested); `Navigation.OpenResults(category)` and `Navigation.StartNewScanWith(folders)` are the cross-page helpers. Dropping a folder anywhere on the window opens Scan with it selected.

## Scan-flow rules
1. Main path uses plain words: three presets (Quick = exact copies only, Photos = + edited/similar pictures, Everything) over the five analysis switches (`Pages/Logic/ScanPresets.cs`). Anything else is under Advanced and a hand-made mix shows as Custom.
2. The overall bar is indeterminate until the engine knows the plan (`OverallKnown`), is capped at 99 % until the scan is done, and each step shows its own exact bar (indeterminate when its size is unknown). ETA is shown only when the engine supplies `PhaseEta`.
3. Errors and skipped files are counted and listed on request; they never stop the scan or open a dialog.

## QA switches (for screenshots, no desktop capture)
`DupScout.exe --page <key> --theme light|dark --size 1200x780 --screenshot out.png --screenshot-delay 1800` with `DUPSCOUT_QA_OPAQUE=1` and `DUPSCOUT_DATA=<scratch dir>`; `--drop <folder>` simulates a folder drop; `--scan <folder>` starts a scan; open dialogs are saved as `<name>-<WindowType>.png`; `DUPSCOUT_QA_TICK=1|move` (with `--group`) ticks the other copies and, with `move`, opens the removal summary (never confirmed), `DUPSCOUT_QA_ROOTS=1` (with `--page history`) opens the "Rescan some folders" dialog, `DUPSCOUT_SCROLL=<px>` scrolls the page, `DUPSCOUT_EXPAND=1` expands the Advanced sections. Page keys: dashboard, newscan, progress, results, exact, images, videos, documents, audio, allfiles, review, photos, refsearch, quarantine, history, performance, settings, models.

### Added in the second UI pass (Photos, People)
* `--dpi N` (100-300): **emulation** of a scaled screen. `--size` then means physical pixels, the window gets size / (N/100) DIPs and the screenshot is rendered by `RenderTargetBitmap` at 96*N/100 dpi, so text and lines are re-rasterised at the scaled size like per-monitor-DPI WPF does. It does not exercise Windows' real DPI plumbing (non-client area, `WM_DPICHANGED`, bitmap-scaled legacy controls). The window cannot exceed the screen (`--size 1600x1000` on this 1536x864-DIP laptop screen gives about 1536x816); the 900 DIP `MinWidth` still applies.
* `--keys "focus:PeoplePanel,Down,Enter,wait:1500,Escape" [--keys-at ms] [--keys-log file]`: raises plain key events on the logical focus and logs where focus is after each step (`Services/QaKeys.cs`). Raised events skip WPF's directional navigation and cannot carry Ctrl/Alt/Shift, so Left/Right/Tab and Ctrl+A are not testable this way.
* Env: `DUPSCOUT_PHOTOS_SECTION`, `DUPSCOUT_PEOPLE_MODE=person|unsorted|review`, `DUPSCOUT_PEOPLE_ID`, plus `DUPSCOUT_PEOPLE_SELECT=n` (select the first n faces), `DUPSCOUT_PEOPLE_FAKE_CHECK=1` (show the "check" badge and the per-person counts on sample data that has none), `DUPSCOUT_PPL_FILTER=who|people|pets|faces`, `DUPSCOUT_PPL_SIDE=1` (open the settings column).
* 5.1.1 (People corrections): `DUPSCOUT_UI_PROBE=<file>` writes how long the UI thread was blocked (a 5 ms dispatcher timer; the gap between ticks is the longest single handler, layout and rendering included) for the scripted scenarios `DUPSCOUT_PEOPLE_BENCH=pick` (with `DUPSCOUT_PEOPLE_MODE=person`, `DUPSCOUT_PEOPLE_PICK=1`: open the person picker, type six keys, quit), `gallery` (type into the gallery search, quit), `flow` (person page: select three faces, a routed Delete key, read the undo bar, press Undo, compare the faces) and `flow-hold` (same, stop with the undo bar showing, for a screenshot). `peoplebench gen|run` in `DupScout.Accuracy` makes and times a synthetic people database. These are QA aids only: nothing runs without the variables.

### Photos / People layout rules
* The Photos page goes compact when its own height is below 800 DIPs: no page description, the "looks alike" rule on one line (full text in its tooltip), smaller margins. (Measure the page, not `Root`: `Root`'s height changes with its margins and the layout flipped at the limit.)
* People: tiles are `ResponsiveGrid` cells; unnamed people show "Add a name"; a caution badge counts faces worth checking; every face shows its match as text and a thin bar, and the tooltip says what the number means; the right-hand "settings and what is stored" column is a toggle (`Settings and privacy`, Ctrl+I) that opens by itself only while people features still need setting up.
* Keyboard (People): arrows, Enter (open person / photo), Esc (clear selection, then back), Backspace and Alt+Left (back; focus returns to the person), Ctrl+F (search), Ctrl+A (all faces), Delete (= "Not this person", a recorded correction, no files touched), Space (select). Photo grids are one Tab stop with arrow navigation.
* `EmptyState` scrolls when the window is too short for its text and button; the mouse wheel goes on to the page when there is nothing to scroll.

### Contrast (WCAG 2.x, computed from the framework's own Light/Dark dictionaries; the app overrides none of these keys)
Body text needs 4.5:1. Light: primary text 15-17, secondary 5.9-6.2, accent text 8.6-9.8, caution/success/critical text 4.5-5.6 on page, card and their tints, text on accent 5.7. Dark: primary 12-17, secondary 8-10.5, tertiary 4.7-5.6, accent text 9-12.7, status colours 6-12.9, text on accent 10.5. Known weak spots that remain: **tertiary text in the light theme is 3.3:1** (the app now uses that brush only for icons and glyphs, not for text), disabled text (2.5:1 light, exempt from WCAG), the attention-blue glyph on its tint in dark (3.0, only used for borders now). Fixed in this pass: search placeholder and the current-file line (tertiary -> secondary), the banner info glyph (attention -> accent text), the scan-step tick (white on the light-green success fill in the dark theme -> text-on-accent). Accent contrast was computed with the framework's default accent; a user-chosen Windows accent colour can change the text-on-accent figure.

### High contrast
Not rendered (the system theme must not be switched). By reading: every one of the 38 brush keys DupScout uses exists in the framework's `Resources/Theme/HC.xaml`, so the `DynamicResource` tokens follow Windows in high contrast; `App.ApplyTheme` now ignores an explicit Light/Dark choice while `SystemParameters.HighContrast` is on and re-applies when it changes. Still fixed colours: file-category colours on Home and the Performance sparklines (decorative, each has a text label), the white/black scrims on photo thumbnails (drawn over photos), the dark Compare viewer panes.
