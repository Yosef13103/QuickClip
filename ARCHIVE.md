# QuickClip — discontinued predecessor to Muninn

QuickClip Personal's last released line remains on custom/main. This archival integration is the best qualified compatible development snapshot, not a newly released version.

The archive retains independent history through archive/history (see ARCHIVE-HISTORY.md on that branch). The history branch deliberately retains commit ancestry without claiming its conflicting implementations have been integrated. Experimental capture (OBS/Kairos and exact-target GPU bridge) and older editor loading work have representative archival refs. Camera PiP and other independently developed variants are indexed in the history branch rather than blindly merged into the final tree.

## Consolidation

The final integration retains the existing replay authorization/packet retention, stalled-video audio bound, hybrid playback mix, share retry, Discord window geometry and restore handling, gallery publication, trim/export, native settings and catalog work. Later consolidation records already-integrated Discord and thumbnail-cache ancestry; incorporates the opt-in isolated recording benchmark; corrects old-schema test reconstruction; and retains sanitized render-failure diagnostics.

Strict Personal Release managed build: zero warnings/errors; the existing strictly compiled native library is unchanged. Full automated regression on 9d9b203e1cf318d9a2af684f9b0d49e8b9ed1357: 1,498 passed, zero failed, 52 skipped, 1,550 total. A short disposable fixture path was required to exercise replay publication without changing the path safety policy. The skipped physical capture/owner-machine scenarios are not release qualification. No new installer or release was published.

Muninn is the active successor. This archive is reference only; do not use it as evidence of Muninn release readiness. Original releases and their migration compatibility remain intact.
