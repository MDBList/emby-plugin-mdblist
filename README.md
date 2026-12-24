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

Start, pause, resume, seek and stop are sent to MDBList right away, plus
the current progress every 15 minutes while playing.

A movie or episode played to the end is marked watched on MDBList at the
time playback finished, not when it started.

A play counts on MDBList only when it stops at or past 80%; a pause keeps
the position to resume from, and a play already recorded in the last 24
hours isn't recorded again.

## Sync

An item Emby can't save watched status or a rating for is skipped with an
error in the log naming the item, and the rest of the sync carries on.
The next sync tries that item once more, on its own (for watched status,
the daily one or "Sync now"), unless you've changed it in Emby since --
that change is sent to MDBList instead. If Emby refuses it again, it stays
out of sync until it's changed again.

A change you make in Emby isn't overwritten by what a sync pulls from
MDBList before it's sent, including one made while a sync is running: it's
sent to MDBList on the next sync.

Deleting a title from Emby leaves its watched status and rating on MDBList;
only the collection follows what's in the library. Marking it unwatched, or
clearing its rating, while it's in the library does remove it from MDBList.

Starting a watched title again and stopping partway leaves it as MDBList
has it: the rewatch is sent when you finish it.

A full sync (for example after the server was off for over a month)
unwatches in Emby only titles MDBList's watched list doesn't have. It
leaves alone titles MDBList couldn't identify when they were sent
(recorded from 1.1.21 on), and a second library entry of a listed title.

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
