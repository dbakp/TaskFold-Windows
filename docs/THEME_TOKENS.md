# Theme tokens and global styles

Owner: `src/Taskfold.App/Theme/Tokens.axaml`, `Theme/Styles.axaml`, `Services/AppTheme.cs`. Views consume everything through `{DynamicResource Name}` (or `Ui.B("Name")` in code) so light, dark, accent and Windows contrast themes all work. Do not hard-code colours, radii or font sizes in views. A gallery of everything below renders with `--capture=<dir> --screen=theme-gallery [--dark]`.

## Colour tokens (brushes, light and dark)

| Token | Use |
| --- | --- |
| `TextPrimary` / `TextSecondary` / `TextTertiary` | Body text / secondary text and labels / hints, counts, placeholders (all meet 4.5:1 on Ground and Cell) |
| `Ground` / `Surface` / `Cell` / `Sidebar` | Window background / popups, menus and sheets / cards and rows / sidebar |
| `SurfaceSunken`, `ChipFill`, `Tray` | Inset wells, chip and pill backgrounds, tray row tint |
| `Separator` | Hairlines and card borders |
| `HoverFill` | Pointer-over on any quiet control or row |
| `PressedFill` | Pressed state (always after `:pointerover` rules; global, do not define it locally) |
| `SelectionFill` | Selected row or segment |
| `FocusRing` | 2px keyboard focus ring colour (accent in text form); set by AppTheme |
| `DisabledFill` / `DisabledText` / `DisabledBorder` | Disabled controls |
| `WindowInactiveText` | Title and chrome text while the window is inactive |
| `Accent` / `AccentFill` / `OnAccent` / `AccentTint` / `AccentTintSubtle` | Accent text and links / filled accent button / text on the fill (black or white by contrast) / 12-16% tint / 7-10% tint for the selected list row. Set by AppTheme from the chosen accent |
| `Crimson`, `CrimsonOnTint`, `CrimsonTint`, `CrimsonFill`, `OnCrimsonFill` | Brand crimson roles (kept for existing views; prefer `Accent*` for new work) |
| `Positive` (alias `Success`), `Negative` (alias `Danger`), `Warning`, `Caution`, `Info` | Status colours. `Warning` is amber text/icon, `Caution` is orange (over capacity, after deadline), `Info` is blue. Always pair with an icon or word, never colour alone |
| `Priority1` to `Priority4` | Priority flag and ring colours. P2 and P3 are opaque and clear 3:1 on the card |
| `Scrim` | Dimmer behind modal sheets |

Fluent control resources are also overridden: `ToggleSwitchKnobFill*`, `ToggleSwitchStrokeOff*` (white knob in both themes, outlined off track), `ListBoxItemBackground*` and `MenuFlyoutItemBackground*` (the shared hover, pressed, selected fills), `TextControlBorderBrush*` (uniform hairline, accent underline only while focused).

## Type ramp (Windows), no text under 12

| Token | Size | Class | Use |
| --- | --- | --- | --- |
| `FontCaption` | 12 | `caption`, `meta`, `chip`, `badge` | Metadata, chips, hints |
| `FontBody` | 14 | `body` (default) | Everything else |
| `FontBodyStrong` | 14 semibold | `bodyStrong`, `sectionHeader` | Section headers, emphasis |
| `FontSubtitle` | 20 | `subtitle`, `emptyTitle`, `inspectorTitle` | Subtitles, inspector and empty-state titles |
| `FontTitle` | 28 | `title`, `screenTitle`, `contentTitle`, `heroTitle` | Page titles (serif face) |
| `FontDisplay` | 40 | `display`, `displayTitle` | Welcome and sign-in only |
| `FontDialogTitle` | 20 semibold | `dialogTitle` | Dialog, sheet and confirm titles. System face (Segoe UI Variable), not the serif |

Older names (`FontSubheadline` 14, `FontFootnote`, `FontCaption2`, `FontScreenTitle`, `FontContentTitle`, `FontHeroTitle`, `FontInspectorTitle`, `FontEmptyTitle`, `FontDisplayTitle`) are aliases onto the ramp. Add the `numeric` class (tabular figures) to times, counts and durations so right-aligned columns line up. Text colour classes: `secondary`, `tertiary`, `note`, `warning`, `caution`, `negative`, `positive`, `disabled`.

## Shape and spacing

`RadiusControl` 4 (buttons, fields, list items, focus ring), `RadiusOverlay` 8 (cards, popups, menus, dialogs), `RadiusXL` 12 (large sheets only), `RadiusPill` (badges and chips only). `RadiusXS`/`RadiusS` = 4, `RadiusM`/`RadiusL` = 8 are aliases for existing views. Spacing: `SpaceXXS` 2, `XS` 4, `S` 8, `M` 12, `L` 16, `XL` 20, `XXL` 24, `XXXL` 32. Sizes: `Checkbox`, `RowMinHeight`, `ContentMaxWidth`.

## Motion

`MotionFast` (120) and `MotionNormal` (200) are milliseconds (`TimeSpan.FromMilliseconds`). `AppTheme.ReducedMotion` is true, and both tokens are 0, when Windows "Animation effects" is off. Use them for every transition; do not hard-code durations.

## Control states (global, no per-view work needed)

Buttons (`primary`, `danger`, `quiet`, `ghost`, `link`, `side`, `tool`, `dayAdd`) have rest, pointer-over, pressed and disabled states. Views that restyle a quiet button must keep `:pointerover` (`HoverFill`) before `:pressed` (`PressedFill`), because Avalonia applies later styles last. Button, ToggleButton, CheckBox, RadioButton, ComboBox, ListBoxItem, TabItem, MenuItem, Slider and Expander draw a 2px `FocusRing` only for keyboard focus (`:focus-visible`); list rows draw it inset. Distinguish keyboard focus (ring) from selection (`SelectionFill`) in custom lists.

## Windows contrast themes

When Windows has a contrast theme on (`PlatformSettings.GetColorValues().ContrastPreference == High`; set `TASKFOLD_FORCE_HC=1` to preview), `AppTheme` replaces the tokens above with the system colours (Window, WindowText, GrayText, Highlight, HighlightText, Hotlight). Status and priority colours collapse to text colour, so never rely on colour alone. `AppTheme.HighContrast` is exposed for custom-drawn controls (CheckRing already honours it); draw with `AppTheme.ContrastInk` when it is non-null. Accent selection is ignored while a contrast theme is active.
