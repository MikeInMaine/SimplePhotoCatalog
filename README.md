# SimplePhotoCatalog

**A free Windows app that describes your photos with AI, so you can search them by what's in them.**

SimplePhotoCatalog looks at every photo in your photo folder, asks an AI to describe it, and saves a
**title, description and keywords** for each one. You can then search your photos by what's in
them ("dog on the beach", "birthday cake", "snow"). Optionally it also writes that information
into the photos themselves, so other programs (Windows Explorer, Lightroom, Google Photos,
Apple Photos, digiKam...) can see it too.

- **Search by content**, date, folder, person, or photo/video type
- **Runs free on your own PC** with Ollama, or with Claude (paid) for the best descriptions
- **Recognizes people** you've named, entirely on your PC
- **Finds duplicates** and similar photos
- **Careful with your files:** "Preview only" is on until you turn it off, and RAW, HEIC and video files are never changed
- **Shared library** for several computers, with the optional SimplePhotoCatalog Server

**[Download the latest version](../../releases/latest)** (Windows 10 or 11, 64-bit)

---

## Before you start: pick the AI

You can use either one, and switch any time in **Settings**.

| | Free, on this PC (Ollama) | Claude (paid) |
|---|---|---|
| Cost | Free | Pay per photo (API credit) |
| Privacy | Photos never leave your computer | Photos are sent to Claude to be described |
| Speed | A few seconds per photo with a graphics card (GPU); 10 seconds to over a minute without one | A few seconds per photo, several at once |
| Quality | Good, simpler descriptions | Best descriptions |

**Free option, one-time setup**
1. Download and install Ollama from https://ollama.com/download/windows (click through the installer).
   Afterwards a small llama icon appears near the clock, which means it's running.
2. In SimplePhotoCatalog, open **Settings**, choose **Free, on this PC (Ollama)**, and click **Download model**.
   The default model `gemma4` is about 7 GB, so this can take a while. On an older PC without a
   graphics card, pick `gemma4:e2b` from the list first: it's smaller and faster.
3. Click **Check**. When it shows a green tick, click **Save**.

**Using the AI on another PC (when this PC is too slow)**
1. On the fast PC: install Ollama and download the model (steps above). Then right-click the llama icon near
   the clock, open **Settings** and turn on **Expose Ollama to the network**. If Windows asks whether to allow
   Ollama on the network, choose **Allow** (Private networks).
2. On the slow PC: in SimplePhotoCatalog's Settings, under "Where does the AI run?", choose **On another PC on my home
   network** and type the fast PC's name (Windows Settings > System > About on that PC) or its address.
3. Click **Check**, then **Save**. The fast PC must be on while SimplePhotoCatalog runs. Photos are sent over your
   home network only.

**Claude option:** sign in at https://platform.claude.com, add a little credit under Billing, then
create a key under Settings > API keys (it starts with `sk-ant-`). Paste it in SimplePhotoCatalog's Settings.

**Either way:** make a backup of your photos before you ever turn "Preview only" off.

---

## Option A: just run it (easiest)

1. On the [latest release page](../../releases/latest), under **Assets**, download **SimplePhotoCatalog-v...-ready-to-run.zip**.
2. Right-click the zip > **Properties** > tick **Unblock** (bottom of the window, if it's there) > OK.
3. Right-click the zip > **Extract All...** > choose a place such as `C:\SimplePhotoCatalog` > Extract.
4. Open the extracted folder and double-click **SimplePhotoCatalog-v....exe** (the version number is part of the name).
   If Windows shows "Windows protected your PC", click **More info** > **Run anyway**
   (this appears because the app is new and not signed by a company).

## Option B: open the code in VS Code and press F5

1. On this project's GitHub page, click the green **Code** button > **Download ZIP**. Unblock it and extract it
   (steps 2 and 3 above), for example to `C:\SimplePhotoCatalog-source`. (If you use Git, clone it instead.)
2. Make sure you have the **.NET 10 SDK**. In VS Code open a terminal
   (menu **Terminal > New Terminal**) and type: `dotnet --list-sdks`
   - If you see a line starting with `10.`, you're set.
   - If not, install ".NET 10.0 SDK" (x64) from https://dotnet.microsoft.com/download/dotnet/10.0,
     then close and reopen VS Code.
3. In VS Code: **File > Open Folder...** and pick the extracted folder
   (the one that contains `SimplePhotoCatalog.csproj`). If asked "Do you trust the authors", click **Yes**.
4. Wait about 30 seconds the first time while VS Code gets ready (watch the bottom bar),
   then press **F5**. The first build downloads a few packages and takes a minute.
   The SimplePhotoCatalog window opens.
   - If VS Code asks you to pick a debugger, choose **C#**, then **Run SimplePhotoCatalog**.

---

## Using SimplePhotoCatalog

1. Click **Settings** and set up the AI you picked (see above), then **Save**.
2. Click **Choose folder...** and pick the *top* folder that holds your year/month folders. To do only some
   folders, hold **Ctrl** and click each one you want (they must be side by side in the same folder), then click
   **Select Folder**: Start then does just those.
3. Leave **Preview only** ticked for the first run and click **Start**. SimplePhotoCatalog
   checks the folder and then carries on by itself; a message only appears if there's a problem. You can click
   **Stop** at any time; next time it continues where it left off and never describes the same photo twice.
   If you'd rather see how many photos it found and confirm first (useful with paid Claude), turn on
   **Ask me before continuing after Start** in Settings.
4. Type in the search box to find photos. Click a result to see the details, double-click to open it.
5. Happy with the descriptions? Untick **Preview only** and click **Start** again. Photos that were
   already described are written into the files without asking the AI again.

### Browsing all your photos

Click **Browse photos** at the top of the main window. You see every photo in the library as a grid, grouped by
month (or by folder when sorted by folder):

- **Search** at the top works together with all the filters on the left: date taken (year and month), folder,
  people (tick several to find photos with all of them), photos/videos/RAW, with or without a location, status,
  and exact duplicates.
- **Sort** by date taken, folder, file size or when it was described. **Size** makes the pictures bigger or smaller.
  **List** shows a table instead of the grid.
- Click a photo to see its details on the right; **double-click** (or Enter) for **full screen**. In full screen:
  ← → for previous/next, **Space** for a slideshow, **I** hides the information, **Esc** closes.
- **Faces, describe again...** shows the photo in the main window, where you can name faces, describe it again
  or remove it.

With a shared library, the storage PC needs SimplePhotoCatalog Server 0.10.0 or newer for Browse.

### Teaching SimplePhotoCatalog who people are

1. Click a photo in the list. Under **People** in the details panel you see each face it found.
2. Click a face and type the person's name (or pick it from the list), then **Save**.
3. SimplePhotoCatalog immediately looks for that person in all your other photos and adds their name.
   Names followed by a **?** are SimplePhotoCatalog's guesses; click one to confirm or correct it.
4. Name the same person in 2 or 3 different photos (different years and angles help a lot).
5. For strangers in the background, click the face and choose **Don't name this face**.

Names become searchable right away (type "Anna beach"). When Preview only is off, the next
**Start** also writes them into your photos as keywords (they show up as Tags in Windows) and in
the standard "Person shown" field. The **People** button at the top lists everyone, with Rename
and Remove. Face recognition runs entirely on your PC, costs nothing, and can be switched off in
Settings. It works on photos SimplePhotoCatalog has already described; older photos are checked for
faces the next time you press Start.

**Naming many faces at once:** click **People** at the top, then **Name faces in groups...**. It shows every
face without a confirmed name, except the ones you chose not to name. Each box holds faces that look like the same person, all checked. Click a face's checkbox to uncheck it if it
isn't that person, type the name and click **Save name for checked faces**. Click the face itself to see
it larger on the right, with the whole photo and the face marked. **Show** at the top picks all faces
you haven't confirmed, only SimplePhotoCatalog's guesses (names with a ?), only faces with no name, or only faces that appear once. Unchecked faces are left alone, and
SimplePhotoCatalog remembers they aren't that person. Boxes that start with "SimplePhotoCatalog thinks these are
Anna" are its guesses: saving confirms them. **Don't name checked faces** is for strangers. Click
**Next page** to see more, and **Look again** after saving to find more faces of the people you just named.
Each box shows up to 48 faces.

Faces that appear only once in your library come last, up to 24 to a box. They start unchecked, because they are
different people: check a face, type the name and save, and the others stay. To skip strangers, check them (or click
**Check all**) and click **Don't name checked faces**; they won't be shown here again. With a shared library, seeing
every face needs SimplePhotoCatalog Server 0.12.0 or newer on the storage PC.

**Looking for missed faces (optional):** version 0.11.0 has a new face finder that finds more faces. New photos use it
automatically. To check photos you've already done, open **Settings** and click **Look for missed faces...**, then press
**Start** for the folder you want. Your faces, names and descriptions stay, and a backup of the library is saved first.
With a shared library, the storage PC needs SimplePhotoCatalog Server 0.11.0 or newer.

### Date taken and location

When you press **Start**, SimplePhotoCatalog reads the date and time each photo or video was taken, and its GPS
location if the camera or phone recorded one, and keeps them in its library. They are shown under **Taken**
and **Location** in the details panel, with a **Show on map** link. Because they're saved, they stay correct
even if the file's own dates change later (for example after copying files or editing them). Photos with no date
inside use the file's date as SimplePhotoCatalog first saw it. This needs no AI and is quick: for photos you described
before version 0.9.0, just press **Start** on their folder once. With a shared library, the storage PC needs
SimplePhotoCatalog Server 0.9.0 or newer.

### Moving, renaming and copying photos

Every photo gets its own permanent SimplePhotoCatalog ID (shown at the bottom of the details panel).
You can move or rename photos inside your photo folder, or reorganize whole folders:
the next time you press **Start**, SimplePhotoCatalog recognizes them and they keep their descriptions,
keywords and people's names. Nothing is described or paid for twice. It recognizes a photo by:

- a fingerprint of the picture itself (works even in Preview only mode), and
- the ID it writes into the photo's metadata (XMP Identifier) when Preview only is off.

Exact copies of a photo that's already described get the same description without asking the AI.
The first Start after upgrading takes a little longer once, while SimplePhotoCatalog fingerprints the
photos it already knows.

### Videos

SimplePhotoCatalog also finds videos (MP4, MOV, AVI, MKV, WMV, MTS, 3GP, WebM, MPG). For each video it takes
6 still frames spread through the video and asks the AI to describe the video as a whole from them, and it
looks for faces in those frames. Videos show a "▶ video" badge; **Play video** opens them in your video player.
The video file itself is never changed: when Preview only is off, the description goes into a small file next to
it named like `clip.MOV.xmp`. A video takes about 2 to 3 times as long as a photo to describe. Frames are taken
with ffmpeg (free, included in the tools folder, LGPL license, see tools\ffmpeg\README.txt).

### Sharing one library between computers (optional)

By default SimplePhotoCatalog keeps its library (descriptions, faces, names) on the computer it runs on.
If your photos live on another PC (for example a PC with USB drives that acts as storage) and you want
to search them from one or more laptops, install **SimplePhotoCatalog Server** on the storage PC:

1. Download **SimplePhotoCatalog-Server-v....zip** from the [latest release page](../../releases/latest). Copy it to the storage PC, unblock it (right-click, Properties, Unblock) and extract it,
   for example to `C:\SimplePhotoCatalog Server`.
2. Right-click **Install - start with Windows (run as administrator).cmd** and choose **Run as administrator**.
   It starts the server now and every time the PC starts, and allows it through the firewall on your home network.
   Notepad then shows the server's name and **access key**. (Later: **Show access key.cmd**.)
3. On each laptop: SimplePhotoCatalog, **Settings**, "Where is the photo library?", choose **Shared, on a SimplePhotoCatalog Server**,
   type the name and access key, click **Check**, then **Save**.
4. Choose the photo folder **through the network** (Network, then the storage PC, then the shared folder), so the
   locations look like `\\STORAGEPC\Photos\...` and work from every computer. Mapped drive letters are converted
   automatically.

The server only keeps the library; it never opens or changes your photos. Several computers can use it at once.
The library is stored on the storage PC in `C:\ProgramData\SimplePhoto Server`. To stop using it, choose
**On this PC** in Settings (each computer's own library is still there). To remove it from the storage PC, run
**Uninstall - stop starting with Windows (run as administrator).cmd**.

**Is the server running?** On the storage PC, double-click **Check if the server is running.cmd** in the server
folder. It shows whether the server is up, whether the network is set to Private (needed for laptops to connect),
and the last lines of the server's log. The server starts about a minute after Windows starts, and is checked every
5 minutes and started again if it stopped.

**Keep the storage PC awake.** If the storage PC goes to sleep, restarts or drops off the network during Start,
SimplePhotoCatalog pauses and shows "Lost connection to the storage PC... waiting". It carries on by itself when the PC is
back, and stops after 15 minutes if it isn't. To avoid this, on the storage PC open **Settings > System > Power**
and set **Sleep** (when plugged in) to **Never**.

### Updating to a new version

Just extract the new zip next to (or instead of) the old one and run the new program. Your
database, settings and people are kept in `%LOCALAPPDATA%\SimplePhoto` and carry over automatically.

To update SimplePhotoCatalog Server: extract the new server zip on the storage PC (for example to
`C:\SimplePhotoCatalog Server 0.12.0`) and run its **Install - start with Windows (run as administrator).cmd**. It stops
the old server and starts the new one; the shared library and access key stay the same. You can then delete the
old server folder.

### A description is wrong?

Click the photo and press **Describe again** to get a fresh description of just that photo.
SimplePhotoCatalog no longer shows the AI the file name, so a name like "teddybear.jpg" can't mislead it.

### What gets changed in your files (only when Preview only is off)

| Photo type | Where the description goes |
|---|---|
| JPEG, TIFF | Inside the photo (XMP + IPTC Title, Description, Keywords) |
| PNG, WebP | Inside the photo (XMP Title, Description, Keywords) |
| RAW (CR2, CR3, NEF, ARW, DNG, ORF, RAF, RW2...), HEIC | The original is **never touched**. A small `.xmp` file with the same name is created next to it (the standard Lightroom uses) |

Existing keywords are kept; SimplePhotoCatalog only adds its own. The photo's "date modified" is kept.

### Good to know

- **Cost:** with the free local AI there is none. With Claude, each newly described photo is one
  paid request: try a single month folder first and check your Claude Console billing page.
  Settings lets you pick a cheaper Claude model (Sonnet 5.5 or Haiku 5.5).
- **Trying both:** to redo photos with the other AI, delete `photos.db` (see below) and run again.
- **HEIC photos (iPhone):** Windows needs the free "HEIF Image Extensions" from the Microsoft Store
  to open them. Without it those photos show up under "problems".
- **Problems** (the link on the right of the status line) lists photos that failed and why.
  They are retried automatically the next time you click Start.
  Picture files over 500 MB are skipped, because they're too big to be photos. Videos can be any size.
- **Thumbnails:** SimplePhotoCatalog keeps small thumbnails in `%LOCALAPPDATA%\SimplePhoto\thumbs` so the list
  scrolls fast. For RAW files Windows can't open, it uses the preview the camera stored inside the file.
  A grey box with the file type means there's no preview: hover over it to see why. For HEIC that
  usually means the free "HEIF Image Extensions" from the Microsoft Store is missing.
- **Moved photos:** if a photo shows "file not found", it isn't where SimplePhotoCatalog saw it anymore. If Windows or
  OneDrive moved your Desktop or Pictures folder, SimplePhotoCatalog finds the photos there by itself. If you moved them,
  choose the folder they're in now and click Start: SimplePhotoCatalog recognizes them and keeps their descriptions.
- **Duplicates:** click **Show duplicates** (next to the search box) to list photos that are exactly the same
  picture, even with different names or in different folders. Each set is listed together ("Duplicate set 2, 1 of 3").
  Click the button again to go back. Edited or resized versions don't count as duplicates; see Show similar.
- **Similar photos:** click **Show similar** to find photos that look alike: smaller or edited copies, black-and-white
  versions, or shots taken moments apart. The first photo in each set is the main one (largest, best-quality file);
  each of the others says how it differs (smaller, brighter, darker, blurrier, cropped, different file type...).
  Select a photo to see the full comparison. The first time takes a while; after that it's remembered.
  Heavily cropped or rotated copies may not be recognized.
- **Removing photos:** select a photo and click **Remove from catalog** to take it off the list. The file
  itself is never deleted or changed. If photos are no longer in the folder (deleted, or moved elsewhere), an
  **"N missing"** link appears under the progress bar when Start finishes. Click it to remove them from the list.
- **Starting over:** Settings → **Clear all data...** removes every description, face and name.
  Your photo files aren't touched, and a backup copy of the database is saved in the data folder first.
- **Screenshots:** the AI labels them "Screenshot of ..." and doesn't treat text shown inside them as the photo's content.
- **If a picture won't show:** click the photo. Under the message there are two buttons:
  **Copy details** (copies the technical details, then paste them with Ctrl+V into an issue on this GitHub page)
  and **Open log file** (opens `log.txt`, which you can attach instead).
- Only one SimplePhotoCatalog runs at a time. Starting it again just brings the open window to the front.
- Your database, settings and a log file live in `%LOCALAPPDATA%\SimplePhoto`
  (Settings has a link to open that folder). The folder has the app's earlier name, SimplePhoto,
  so existing libraries keep working. Deleting `photos.db` there starts the database fresh.
- Faces are found with YuNet (BSD license) and recognized with ArcFace from the ONNX Model Zoo, which publishes it
  under Apache 2.0. ArcFace was trained on InsightFace's data, and InsightFace says models trained on it are for
  **non-commercial research only**. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- Ollama (https://ollama.com) is a separate free program; SimplePhotoCatalog talks to it on your own PC.
- ExifTool (by Phil Harvey, https://exiftool.org) is included in `tools\exiftool` and does the
  actual metadata writing.

## Related

[SimplePhotoRepair](https://github.com/MikeInMaine/SimplePhotoRepair) repairs photos of a few megabytes that have
somehow become huge, even gigabytes.

---

## For developers

- **Built with** C#, .NET 10 and WPF, with SQLite for the library. `SimplePhotoCatalog.csproj` is the app;
  `Server/SimplePhotoCatalog.Server.csproj` is the optional server, which shares the library code in `Services/`.
- **Build:** `dotnet build SimplePhotoCatalog.csproj` and `dotnet build Server/SimplePhotoCatalog.Server.csproj`.
  The first app build unpacks ffmpeg from `tools/ffmpeg/ffmpeg.zip`.
- **Make a release:** set `<Version>` in both project files and the version in `.vscode/launch.json`, commit, then
  publish a release with a new tag such as `v0.10.1` on the Releases page. GitHub builds the zips and adds them to it
  a few minutes later.

## License

Copyright (C) 2026 SimplePhotoCatalog contributors

SimplePhotoCatalog's own code is free software under the **GNU General Public License, version 3** ([LICENSE](LICENSE)).
You can use, change and share it, but if you share a changed version you must share its source code under the same
license. It comes with no warranty.

As an additional permission under section 7 of that license, you may combine SimplePhotoCatalog with the face detection
and recognition models listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and share the result, although
those models have their own terms.

Bundled and downloaded components have their own licenses:
see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
