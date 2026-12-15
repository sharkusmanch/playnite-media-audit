# Media Audit

Media Audit scans your Playnite library for missing media and artwork that fails your quality checks. It tags affected games and can repair media for installed games or games matched by saved Playnite filters.

**Upgrading from 1.x**

Your existing scan settings carry over. Automatic repair, YouTube search and artwork replacement are opt-in. To try a single repair pass, review the [repair settings](#repair-installed-game-media) and choose **Extensions → Media Audit → Repair Installed Game Media**.

## Features

- **Automatic scanning** -- detects media changes via Playnite events and rescans affected games, with optional interval-based background scanning
- **Configurable standards** -- set expected aspect ratios, resolution limits, and tolerances for each media type
- **Presets** -- built-in presets for common standards (Steam, Epic, GOG, IGDB, SteamGridDB, and more)
- **Tag-based results** -- automatically tags games with issues (e.g. "Undesired Cover", "Missing Trailer") for easy filtering
- **Installed game repair** -- optional background downloads for missing trailers, logos and artwork, with a separate setting for backed-up artwork replacement
- **Covers** -- aspect ratio and resolution validation with presets for Steam, Epic, GOG, IGDB, portrait, and landscape formats
- **Icons** -- square aspect ratio and size validation
- **Backgrounds** -- landscape validation with presets from 720p to 4K and ultrawide
- **Logos** -- aspect ratio and resolution checks via ExtraMetadata
- **Trailers and microtrailers** -- existence checks via ExtraMetadata
- **Game music** checks for local tracks from UniPlaySong or PlayniteSound. A non-empty track in either player’s folder for the game counts. The check ignores partial downloads and metadata files.

## Installation

Download the latest `.pext` from [Releases](https://github.com/sharkusmanch/playnite-media-audit/releases) and open it, or install from the Playnite add-on browser.

## Setup

Open **Extensions → Media Audit → Settings**. The five tabs share your saved profile.

| Tab | What you can change |
|---|---|
| Games | Include or exclude Playnite filter presets and preview how many games match. |
| Audits | Pick media checks, the scan schedule, missing artwork reporting and notifications. |
| Repairs | Configure automatic repairs, the global limit, download sources and replacement options. |
| Artwork | Choose presets or edit aspect ratios, tolerances and pixel limits. Ratios accept fractions such as 16:9 and decimals such as 1.5. |
| Tags | Turn tagging on or off and edit the tag name for each media type. |

Scans run automatically when a game is installed, added as installed, or its icon, cover or background reference changes. Use **Extensions** > **Media Audit** > **Scan All Game Media** for a full library scan.

**Report missing icons, covers and backgrounds** controls missing references and missing files for those three fields. Extra media checks have their own switches. Trailer and music checks require a non-empty file with the expected extension. They do not decode media during routine scans. Existing videos, including empty ones, are left untouched for review. Skipped, remote or unreadable images retain their current tags.

## Choose games with Playnite filter presets

By default, scans cover your library or manual selection and repairs cover installed games. To choose a different set, open **Media Audit → Settings → Games**.

1. Turn on **Use filter presets for scans and repairs**. Choose **Include** next to at least one saved Playnite filter. Games matching any included preset qualify, once per game.
2. Choose **Exclude** next to any presets you want to omit. Exclusions win even when another preset includes the game.
3. Select **Preview matches** to see the total and how many games are uninstalled. Previewing never downloads or tags anything. All matching games share the same repair limit.
4. Save the settings. Use **Scan matching games’ media** to audit, or **Repair matching games’ media** to run a repair. The selected-games command checks only selected games that also match.

**Uninstalled games qualify in preset mode.** This overrides the individual installed-only checks while the mode is enabled. The same filters apply to scheduled scans, game updates, automatic repairs and manual commands. The enabled media checks and download choices still apply. A filter named “Missing Trailer” selects games, so those games may also get other enabled repairs.

Preset IDs survive renames. Membership is evaluated at run time. If a preset is deleted or cannot be evaluated, the pass stops. Clear the missing selection or choose a replacement in Settings. Games outside the filters keep their tags and retry history. Turning preset mode off restores the normal scope and the saved installed-only options.

## Repair installed game media

In **Media Audit → Settings → Repairs**, choose which media to repair. Turn on automatic repair for unattended operation, or use **Extensions → Media Audit → Repair Installed Game Media** for a single pass. The ordinary scan commands only audit and tag.

| Setting | Default | Effect |
|---|---|---|
| Automatic repair | Off | Checks installed games on startup, installation, library updates and every four hours. |
| Prioritize new games | On | Handles first attempts before retries, starting with new installations and recent additions. |
| Global repair limit | 5 | Limits all repair attempts across games and media types, including first attempts, retries and manual runs. Set to 0 to pause repairs. |
| Rolling window | 60 minutes | Counts attempts in the preceding interval. Each slot becomes available when that attempt leaves the window. |
| Download trailers from Steam | On | Looks for missing full trailers. Requires FFmpeg and FFprobe. |
| Search YouTube | Off | Uses yt-dlp to look for an official trailer when Steam has none. Requires trailer downloads to be enabled. |
| Download logos from Steam | On | Fills missing logos even when logo quality checks are off. |
| Fill missing artwork | On | Gets covers, backgrounds and icons in Playnite’s configured provider order for each field. |
| Prefer 4K backgrounds | Off | Looks for a matching image at least 3840 × 2160 during repair. Falls back to the first lower-resolution image that passes your checks. |
| Back up and replace artwork | Off | Replaces images that fail an enabled check when a suitable replacement is available. Requires the corresponding download option. |

The download options apply to manual and automatic repairs. Enabling a download option alone does not start a repair. Existing tag names are preserved on upgrade. New profiles use the current language for default tag names.

### How repair works

- Automatic repair checks eligible games after startup, installation and library updates. It also checks local files every four hours. Starting a game or editing settings pauses repair. When play or editing ends, unfinished manual work resumes in the same Playnite session, preserving new-install priority and completed attempts.
- **Prioritize newly installed and recently added games** puts first attempts ahead of retries. Games just installed in this session go first, followed by the most recently added installed games. Turn this off to keep visible games first.
- **Global repair limit** defaults to 5 attempts per **rolling window** of 60 minutes. Manual and automatic runs share this limit across all games, presets and media types. Each attempt to repair one media item uses one slot, even if no match is found. A trailer and a cover for the same game use two slots. One attempt may query several providers. Scans, tagging, previews and skipped items use no slots. Setting the limit to 0 pauses downloads and replacements while audits continue.
- The extension records attempts before starting work and keeps the rolling history in `repair-retry-history.json` across restarts and settings changes. Deferred items retain their previous backoff. Automatic repair resumes as slots open. Manual repair can bypass the individual retry wait and still uses the global limit.
- An unsuccessful download waits **1, 3, 7, 14, then 30 days** between attempts, capped at 30 days. Each game's trailer, logo, cover, background and icon have independent timers stored in `repair-retries.json` in the extension data folder. Repairing an item or finding it fixed locally clears its timer. A manual repair bypasses the wait.
- Covers, backgrounds and icons follow the saved per-field order in **Playnite → Settings → Metadata**. The extension reads this order each pass, skips disabled imports and asks loaded providers in background mode. Official Store uses the game's owning library. By default the first image that passes the configured size and shape checks wins. Providers determine which game their search matches.
- **Prefer 4K backgrounds** can query additional providers until one returns a suitable 4K image. Existing backgrounds that pass your checks stay in place. Under **Artwork**, use **16:9 (exact, any resolution)** to accept smaller widescreen images or **16:9 4K** to require at least 3840 × 2160. Use **Square 1:1 (exact)** for square covers.
- By default existing images stay in place. **Back up and replace artwork** permits replacement only after a failed, enabled quality check. Media Audit copies the original and records its reference under `ArtworkBackups/<game ID>/<timestamp>-<field>` inside its extension data directory. To restore a previous image, select the saved original in Edit Game, or copy a logo back to the game's ExtraMetadata folder. Disable replacement first if you prefer to keep the original.
- A failed lookup is saved before starting the next media item. Unreadable images and disabled checks retain their retry history. If the per-item history is locked or damaged, Media Audit leaves it intact and pauses downloads. Restore a known good copy or release the lock before trying again.
- Steam trailers and logos use a Steam app ID or a single linked Steam store page. A title search requires a unique exact name and matching release year. It skips emulated games and known non-computer platforms. Conflicting Steam results block YouTube fallback. For the optional verified-channel fallback, Media Audit requires a matching platform label or a release-year upload for a computer title. Emulated games require an explicit platform match.
- New trailers must be identified as trailers, last 15 seconds to 7 minutes, have H.264 video and AAC audio, and pass a sample decode. Missing FFmpeg or FFprobe pauses trailer work before downloads. Existing videos stay in place. Extra Metadata Loader uses `VideoTrailer.mp4` and `Logo.png`.
- Artwork providers may return image data, a local file or an HTTPS URL. Icon downloads use the largest frame within your size and aspect limits. A concurrent logo download takes priority over an automated replacement.
- Configure FFmpeg, FFprobe and yt-dlp in Extra Metadata Loader or put the tools on PATH. Steam lookups send game names or app IDs to Steam, and logo lookup uses the public SteamCMD API for artwork paths. Enabling YouTube search sends game titles to YouTube. Review `extensions.log` for repair results.

Automatic repair, YouTube search and replacement are off on a fresh install. Music and microtrailers are audit-only.

## Building

Requires .NET Framework 4.6.2 SDK and [Task](https://taskfile.dev).

```bash
git clone https://github.com/sharkusmanch/playnite-media-audit.git
cd playnite-media-audit
task all
```

## License

[MIT](LICENSE)
