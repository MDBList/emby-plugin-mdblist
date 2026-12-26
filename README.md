# emby-plugin-mdblist

> **⚠️ Requires Emby Server 4.10 or newer (currently the beta channel).**
> The settings page uses Emby's newer GenericEdit UI system, which isn't
> present on 4.9 stable -- on 4.9 the plugin will load (visible in the
> server logs) but will **not** appear on the Plugins screen.

An Emby server plugin that syncs watched status and ratings two-way with
[MDBList](https://mdblist.com), pushes library/collection membership, and
reports live playback progress via scrobbling. Uses MDBList's incremental
sync API (`/sync/last_activities` + `/sync/journal`) for cursor-based
updates rather than full-library reconciliation on every run.

This is a port of the design proven in
[jellyfin-plugin-mdblist](https://github.com/linaspurinis/jellyfin-plugin-mdblist)
(itself a port of [kodi-mdblist-scrobbler](https://github.com/linaspurinis/kodi-mdblist-scrobbler)).

## Status

Early development.

## Scrobbling

Start, pause, resume, seek and stop are sent to MDBList right away (a seek
once you stop skipping), plus the current progress every 15 minutes while playing.

A movie or episode played to the end is marked watched on MDBList at the
time playback finished, not when it started.

A play counts on MDBList only when it stops at or past 80%; a pause keeps
the position to resume from, and a play already recorded in the last 24
hours isn't recorded again.

## Sync

An item Emby can't save watched status or a rating for is skipped with an
error in the log naming the item, and the rest of the sync carries on.
Later syncs try it again, unless you've changed it in Emby since -- that
change is sent to MDBList instead.

Resume points from MDBList (off by default) let you continue in Emby what you
paused on another device. Checked every 15 minutes. Only unwatched
titles get one, along with the date it was paused, and only when it was paused after it was last played
in Emby. Left out: anything under 5% in or shorter than 5 minutes, and files
with several episodes. Clearing a resume point on MDBList doesn't clear it in
Emby.

A change you make in Emby is sent right away. If that fails, it's kept, also
through a restart, and sent on the next sync. When a title changed on both
sides, the later watch wins, and otherwise the later change.

If MDBList rejects a watched change or rating in a batch, the plugin retries it once. A second rejection is logged and skipped. Rejected collection items are tried again by the daily sync or "Sync now", not after every library scan.

MDBList is checked for changes every 15 minutes. Once 24 hours have passed
since the last complete full sync, that check does one, also after a server
restart. Titles deleted from Emby are removed from the collection only by that
one or "Sync now". The "MDBList Sync" scheduled task has no schedule of its
own: it's there to start one by hand.

A title added to Emby gets the watched status and rating it has on MDBList,
which finds it by its IMDb, TMDb or TVDB id.

Deleting a title from Emby leaves its watched status and rating on MDBList;
only the collection follows what's in the library. Marking it unwatched, or
clearing its rating, while it's in the library does remove it from MDBList.

Starting a watched title again and stopping partway leaves it as MDBList
has it: the rewatch is sent when you finish it.

Several copies of a title in the library (e.g. in two libraries, or a
replaced file) have the same watched status and rating: watching, rating or
clearing one does it for all, and a new copy of a title you've watched or
rated gets them too.

A file with several episodes has one watched status in Emby: watching one of
them on MDBList marks the file watched, and the others on MDBList with it.
It stays watched while any of them is watched on MDBList.

Only marking a title unwatched or clearing its rating removes it on MDBList,
not finding it without them. So one cleared while the plugin is off isn't
sent: do it again with the plugin on.

After more than 30 days without a sync, titles unwatched or un-rated on
MDBList meanwhile stay as they are in Emby. Watches and ratings from both
sides are still synced.

If over 30% of your collection (and more than 15 titles) would be removed at
once, nothing is: it's more likely that the library wasn't read right.

"Ignore thumbs-up/down as ratings" leaves out ratings of exactly 1 and 10,
which is what Emby's thumbs save. Other ratings, and clearing one, are sent.

## Languages

The settings page is in English and Simplified Chinese, following Emby's
language -- there's no language setting in the plugin itself.

## Installing

Emby has no self-hosted plugin-repository mechanism for third-party plugins
(unlike Jellyfin/Kodi) -- manual installation is the only real distribution
path, confirmed against Emby's own guidance:

1. Download the latest `emby-plugin-mdblist-*.zip` from the
   [Releases page](https://github.com/linaspurinis/emby-plugin-mdblist/releases).
2. Extract it -- you'll get a single `Emby.Plugin.MDBList.dll`.
3. Copy that file into your Emby Server's `plugins` folder (e.g.
   `/config/plugins` in the official Docker image, or
   `%ProgramData%\Emby-Server\plugins` on Windows).
4. Restart Emby Server.
5. Go to **Dashboard → Plugins → MDBList** to open its config page:
   - Pick the Emby user to link.
   - Click **Connect to MDBList** and follow the device code flow (visit the
     shown URL, enter the code, approve on MDBList).
   - Choose which categories to sync (watched status, ratings, collection,
     live scrobbling) and save.

## Local development

Requires the .NET 9 SDK (`brew install dotnet@9` on macOS) and Docker.

```sh
cd dev
docker compose up -d
```

This starts a local Emby Server 4.10.0.30 on `http://localhost:8097`, and
extracts the real `MediaBrowser.*.dll` reference assemblies from that same
pinned image into `dev/system/` (no current NuGet packages exist for these
-- see the plan for why).
