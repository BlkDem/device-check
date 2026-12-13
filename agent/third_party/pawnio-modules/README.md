# PawnIO modules

Signed module blobs for the [PawnIO](https://pawnio.eu/) driver, loaded by the agent only when the user asks to read
memory timings (elevated helper, see agent/README.md).

| File | From | SHA-256 |
|---|---|---|
| `AMDFamily17.bin` | [namazso/PawnIO.Modules 0.2.12](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.12), `release_0_2_12.zip` | `dae74615761b78bdf064dfb3e136252ddcc6fc727d88f14738d0e5800d427a91` |

Unmodified. License: GNU LGPL 2.1 (`COPYING`). Source: https://github.com/namazso/PawnIO.Modules/blob/0.2.12/AMDFamily17.p

The driver verifies the module signature on load, so a modified blob is rejected. The driver itself is not bundled:
it is installed separately (`winget install namazso.PawnIO` or https://pawnio.eu/).
