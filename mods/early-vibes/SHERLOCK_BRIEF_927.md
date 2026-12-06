# Sherlock — read-only analysis request: ITR1 → ITR2 `927` no-effect test

**Role boundary:** analysis and strategy only. Do not edit code/assets, rebuild or upload a package, run a game test, change branches, or resume `905`/fragment work. Return a ranked diagnosis and the smallest safe next experiment; clearly separate evidence from hypotheses.

## Question
Why did the material-only v1.0.0 show no visible change on any of the three intended ITR2 locations?

- Kolhoz → Outskirts / Town
- Construct / Bolotky Village → Romashka / Forest
- Buffer / Pervomay Route → Kalasaare / Peninsula

## Confirmed by user or local offline checks

- Steam `AppState` for appid `2307350` reports `buildid=26899127` and `TargetBuildID=26899127`, matching the package target.
- User reports **0/3 visible changes**. They install the package directly in `IntoTheRadius2/Content/Paks`, not in `~mods`; do not ask them to repeat this.
- User's screenshot shows `%LOCALAPPDATA%/IntoTheRadius2/Saved/Logs` empty. One launch with `-log` also produced no game log.
- Attached `UE4SS-14.log` is UE4SS 3.0.1 Beta / UE 5.5. It contains no `pakchunk927`, package stem, `.utoc/.ucas`, `Mounted IoStore container`, `Mounted Pak file`, `LogIoStore`, or `LogPakFile`. Its `RevolverSwingOut` hook errors are unrelated.
- The v1.0.0 archive has a valid ZIP CRC and the expected `.pak/.utoc/.ucas` trio. Offline IoStore readback returns all six manifest paths: `MI_TownSky`, `MI_ForestSky`, `MI_PeninsulaSky`, `MI_RadiusInnerRing`, `MI_Radius_InnerGlowCircle`, and `MI_DetailedRadiusRings`. This proves offline integrity only, not game mount or active material slots.
- Package link: https://drive.google.com/file/d/16oXXy14axa1b-EocUEaKRSKPyZ2BIFxK/view?usp=drivesdk ; SHA-256 `5e87dde37ee845ad633ce1a455e8ea4203d815b9ba0a09b44141d71ad5dfcf40`.
- A read-only UE 5.5 source check indicates the stock loader includes `ProjectContentDir/Paks` and recursively enumerates `.pak` files below it. Thus `Content/Paks` root should be discoverable by the stock path; retail ITR2 may differ, and mount/priority is not proven. Do **not** assert that root-vs-`~mods` alone is the cause or ask the user to relocate/reinstall again.

## Still unknown

- Whether the exact three companion files were all present together during the reported launch; whether any conflicting `pakchunk927` or same-MI override was present.
- Whether retail ITR2 mounted this container and whether the three sky MIs / three Radius MIs were the live, visible material instances in the active PC layer.
- The exact in-game test conditions and HMD mode. Do not infer them.

## Requested output

1. Rank the remaining hypotheses (container not mounted, conflicting/late override, active slot/runtime instance differs, or the changed values are not perceptible in the tested state) and state what evidence supports each.
2. Assess what stock UE 5.5 recursive Paks discovery does—and does not—establish for this retail build and the user's `Content/Paks` install.
3. Recommend one minimal, read-only way to distinguish mount failure from inactive MI binding when no engine log is produced. Avoid proposing a rebuild or another blind visual A/B.
4. Keep this separate from the new base-retexture task. Its Drive plan is saved locally as `google_drive/АНТИГОЛУБИЗАЦИЯ_ПЛАН.txt`; do not modify that task or its assets as part of this diagnosis.
