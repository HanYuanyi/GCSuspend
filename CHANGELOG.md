# Changelog

## 1.3.2

- **Fixed a bug that could leave the GC disabled forever, until the process was killed.** When the plugin was *not* suspending (for example "Only in H scene" enabled while you were in the character maker or the main game), losing and then regaining window focus made the background tick write the suspend counter to 1 without actually owning the suspension. The panel kept showing the red "not suspended" state, and no code path would ever release the counter again — so the managed heap grew with no collection at all
- Because the foreground safety valve only runs while the plugin is suspended, the heap limit (16 GB) had no effect in that state. Lowering it to 2 GB did not trigger anything either — there was simply nothing left reading it
- The two "re-assert the suspension" writes in the background tick now only fire while the plugin actually owns the suspension
- Regaining focus now self-heals: if the plugin is not suspended but the counter is set, it is released back to 0
- Panel status line no longer reads "yes" / "no": it is now `Suspended: (GC disabled)` / `Suspended: (GC enabled)`
- This very likely explains the out-of-memory crash reported on 1.3.0/1.3.1: it happened in the "not suspending" mode with plenty of free physical memory, which matches exactly the state described above

## 1.3.1

- Fixed a CPU sawtooth in the background (2.7% ↔ 5% every second). With `runInBackground` off the managed heap cannot grow, so reading it every second was pure waste — and `GC.GetTotalMemory` has to take the Boehm allocator lock, which slowed down allocations on the main thread. The heap check is now skipped entirely in that mode; the single collection on focus loss still runs
- With `runInBackground` on, the background heap check is now throttled to every 5 s instead of every second. The heap can overshoot the background limit by at most ~500 MB, which is still far below the foreground limit, and it cuts the allocator-lock contention by 80%
- Chinese display name is now "GC 智能控制"

## 1.3.0

- **Background cleanup.** When the game loses focus it collects once immediately, then keeps checking the managed heap against a background limit (default 5 GB) and collects again whenever it is exceeded. Works for both `runInBackground` settings; the foreground safety valve steps aside while the game is in the background
- Fixed the background collection silently doing nothing. `GC.Collect` is ignored while GC is suspended, so the counter must be released first (`SetGcPaused(false)`) and restored afterwards
- Fixed two races: the foreground safety valve re-suspending GC in the middle of a background collection, and two threads passing the collection throttle at the same time
- New switches: "Enable background cleanup" and "Collect once immediately after switching to the background"
- The monitor hotkey is now configurable (default F8) instead of hard-coded
- English display name stays **GC Suspend**; the Chinese build is titled "GC 智能清理"
- Settings sections renamed to General / Background / Display
- "Min seconds between trims" moved to the General section, right below "Process memory floor"

## 1.2.1

- Reverted the heap limit slider to a plain whole-GB slider (1–32 GB). The custom drawer that also allowed decimals laid out incorrectly in the F1 panel

## 1.2.0

- Removed "Also release native memory", "Force collect key" and the manual trim hotkey. The asset unload only ran on the heap-over-limit path, which never triggers when the heap stays small, so it did nothing
- Heap limit is now in GB (1–32) instead of MB, so it still works on machines with plenty of RAM
- Renamed "Minimum occupancy (MB)" to "Process memory floor (MB)" so it is not mistaken for the heap limit
- Default cooldown between trims is now 10 s
- Monitor panel also shows system memory and the last trim (trigger percentage, before → after, elapsed time)

## 1.1.0

- Process memory cleanup is now fully independent of GC
  - Triggered by system memory percentage instead of the managed heap, so it also works while GC is not suspended
  - The working set is trimmed on a worker thread, so the main thread never stalls
  - It only moves our pages to the standby list - the same thing Windows does under pressure - so other programs no longer get squeezed
- New options: "System memory trigger (%)", "Process memory floor (MB)", "Min seconds between trims"
- "Also release native memory" is no longer tied to the collection path

## 1.0.0

- Initial public release
- GC suspend counter located by byte signature instead of hardcoded offsets
- Counter address computed from the instruction displacement, cross-checked between `GC_enable` and `GC_disable`
- Supports Koikatsu, Koikatsu Party, CharaStudio and KoikatuVR
- Verified against retail, Party, VR `mono.dll` builds
- Falls back to `monoPatcher.dll` when the signature is not found
