# Protocol changelog

Every change to a line format or Steam lobby key against DeadCellsMultiplayerMod 0.5.1 (commit 57af5cf, protocol 19)
is recorded here (project plan section 5.6). Alpha3 refuses every older peer, so these changes need no compatibility path.

## 0.3.0-alpha.0 (M0b)

- Handshake: `HELLO|100|TwinCells-0.3.0-alpha.0` and `WELCOME|100|TwinCells-0.3.0-alpha.0` (was `|19|0.8.91`). Same
  3-field shape; the protocol number and an exact (case-insensitive) build match are still required, until M6.
- Line formats behind the handshake: unchanged from protocol 19 (protocol 100 is the 0.5.1 wire format under a new
  number, chosen far from 19 so 0.5.1 and Alpha2 refuse on the number).
- Steam lobby keys written by the host: `tc_proto=100` and `tc_build=TwinCells-0.3.0-alpha.0` (new, written first),
  then `dccm_protocol=100`, `dccm_build=TwinCells-0.3.0-alpha.0`, `dccm_joinable`, `dccm_host_steam_id` as before.
  `dccm_mod` is now `TwinCells` (was the base mod name), which also scopes the lobby-code search.
- Steam join: a lobby whose legacy keys are visible but that has no `tc_proto` (0.5.1, Alpha2) is refused with the
  Twin Cells refusal text; a Twin Cells lobby with another `tc_proto`, `dccm_protocol`, `dccm_build` or `tc_build` is
  refused as another build. A Twin Cells lobby whose `tc_*` keys are not visible yet is treated as still propagating.
