# GH3-Sync local review

## December 12, 2026

The two-page v1.1.0 report describes five groups of changes. This review covers the working tree and the local Studio-Release build. The public release remains unchanged.

| Report item | Review and follow-up |
| --- | --- |
| Compiler recovery and backups | Verified nonempty keys.txt, Skeletons.txt, SongCategories.txt and Sections.txt in the build. Snapshots now receive the actual game path. A failed pre-compile backup stops compilation. A post-install backup failure is reported separately. The paired setlist lives under DATA/customs.pak.xen. |
| Compile and install menu | Retained retry and uncompiled status. Check for chart, audio bank, audio index and membership when a nonempty setlist map is available. An empty map cannot establish membership. |
| Tour trophies and profile | Retained the separate trophy view and adjusted dialog sizing. Privacy explains the hidden email field and pauses automatic cover lookup. Saving a masked profile preserves its email. |
| Experimental creator options and version | Kept the experimental labels and version. Removed the second pass over charts after signing and compilation. The creator handles sections, trade-offs, boss conversion and signing before compilation. |
| Distribution | Built locally. No release signing, installer distribution, upload or production service checks. |

## Original chart references

These local Expert charts illustrate how much chord density varies. The mapper uses detected pitches and attacks instead of imposing a chord quota. Holds here are at least 300 ms.

| Song | Strikes | Chords | Holds | Median gap in ms |
| --- | ---: | ---: | ---: | ---: |
| Barracuda | 858 | 168 | 115 | 214 |
| Before I Forget | 1091 | 827 | 154 | 207 |
| Black Magic Woman | 728 | 129 | 125 | 242 |
| Slow Ride | 551 | 193 | 122 | 267 |
| Cliffs of Dover | 1240 | 41 | 42 | 113 |

## Verification boundaries

Offline UI checks covered ten pages at three widths in both contrast modes and library layouts through 5,000 rows. The original review passed 144 regression checks. The subsequent display pass cleared WFO0003 and passed 171 regressions. UI checks verify per-monitor V2 awareness on hidden Windows handles, simulated 125–200% layouts, and Highway editor button availability. Moving between physical displays remains unverified.

A 35-second WILDFLOWER excerpt produced a matching-duration crowd track. Guitar analysis returned 490 raw pitch candidates at 73.8 BPM. The fixture lacked a bass stem. These results verify execution and duration. They do not measure note accuracy against a hand-authored WILDFLOWER chart or establish listening quality.

Remaining live checks include provider responses for missing covers, subjective crowd balance, controller operation, full-song gameplay, career restore and installer behavior. Existing songs were left intact.
