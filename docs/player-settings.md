# Player settings Twin Cells changes

Twin Cells changes one option of the game itself, outside its own settings file: the "D-Pad function" option, through
part 27 (CoopPadFix, ported in M1 batch B7b from Alpha2 unit U5). This page says what is changed, where, when, and how a
player keeps or undoes it (migration design 2.2 row 27, D-M1-16; port review 2.6, 2.9). No other part of Twin Cells
writes a game option, a profile or a save slot.

## What is changed

- The option: `Options.dpadFunction`, the game's own Settings entry "D-Pad function" (0 = Movement, 1 = Camera, 2 = Bound
  input). Dead Cells v35 defaults it to 2, which leaves the D-pad unbound; Twin Cells sets it to 0 (Movement) so the
  D-pad moves the hero.
- The file: the game's options file `save\dc_options.json` in the game folder (the file `Options.save()` writes; it also
  holds the game language `lang`). The change is made on the options the game has just loaded (`$Options.load`), then
  the game's own `Options.configController(null)` binds the D-pad to movement when a controller is ready, and the game's
  own `Options.save()` writes the file.
- The option is global: it also applies to solo play. Whether Steam Cloud carries `dc_options.json` to other PCs is not
  known.

## When it is changed (once per copy of the game)

| Options file before the game loaded it | Decision marker | D-pad option | A gamepad action bound to a D-pad code | Outcome | Option written | Marker written |
|---|---|---|---|---|---|---|
| absent (a new copy) | not read | not 0 (1 or 2) | - | `new-copy-default` | yes, set to 0 | yes |
| absent | not read | 0 | - | `new-copy-movement` | no | yes |
| present | present | any | - | `kept-marker` | no | no |
| present | unreadable | any | - | `postponed-marker-unreadable` (warning) | no | no |
| present | absent | 2 | cannot be read | `postponed-bindings-unreadable` (warning) | no | no |
| present | absent | 2 | yes | `kept-bound` | no | yes |
| present | absent | 2 | no | `migrated` | yes, 2 -> 0 | yes |
| present | absent | 0, 1 or other | - | `kept-movement` / `kept-camera` / `kept-other` | no | yes |

The log line `[CoopPadFix] D-pad: <outcome> (dpadFunction <before> ...)` reports each decision. Once a marker is
written, the decision is never taken again: a player who sets "D-Pad function" back to 2 keeps it.

## Where the decision marker lives

- Player mode: `CoopPadFix.state` in Twin Cells' data folder, `coremod\data\TwinCells\CoopPadFix.state` (the module data
  root ModuleHost hands part 27).
- Upgrade from Alpha2 or the standalone CoopPadFix (decision D-M1-16): when Twin Cells' marker is absent but an old marker
  exists in `coremod\data\CoopPack\` (the Alpha2 pack) or `coremod\data\CoopPadFix\` (the standalone part), that old
  folder is used instead, the pack's first (`ModuleContext.PadMarkerRoot`, src/Platform/ModuleContext.cs). A present old
  marker decides `kept-marker`, which writes nothing, so a player's earlier choice is kept. The old folders are never
  deleted. (Only when the options file itself is missing does the part decide again; it then records its marker in the
  folder it was given.)
- QA runs (`COOP_PROBE=1`): `<game>\qa\CoopPadFix\<COOP_QA_PAD_STATE or default>\CoopPadFix.state`, so an audit copy keeps
  no state outside its run folders.

## How to keep the game's own behaviour

- Switch the whole part off: `TC_PAD_DISABLE=1` (alias `COOP_PACK_PAD_DISABLE=1`), or the part's own `COOP_PAD_DISABLE=1`.
- Switch off only the D-pad change: `COOP_PAD_DPAD_DISABLE=1` (the DualSense glyph rename stays).
- Undo a migration: set "D-Pad function" back in the game's settings; the marker keeps that choice from then on.

The other two hooks of part 27 change nothing on disk: a DualSense pad's name is shown to the game as "PS5 <name>" so it
picks PlayStation glyphs (`COOP_PAD_GLYPHS_DISABLE=1` keeps the native name), and a "Pad connected" log line is written
when the first pad becomes active. The game's own Settings > Video > Icons > "Icons used" still overrides the glyphs.
