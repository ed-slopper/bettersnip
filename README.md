# BetterSnip

Press a key, your screen freezes, crop the bit you want, scribble on it, press the key again. It's on your clipboard, ready to paste. Crop with the right mouse button instead and it records a video.

- **Print Screen**: grab the screen the mouse is on
- **Left drag**: crop to the part you want, or just left click to keep the whole screen
- **Right drag**: record that part as an mp4, or just right click to record the whole screen
- **Drag again**: draw inside it with the marker
- **Triangle slider**: how thick the marker is
- **Color dots**: ten marker colors. Your size and color stick until you quit BetterSnip
- **Print Screen again, or the blue ✓**: copy it and close
- **Red ✗**: close without copying
- **Gray ↶**: undo the last stroke
- **Purple ↑ (Catbox)**: upload it in the background and copy a direct `.png` link
- **Green ↑ (Imgur)**: copy it, open Imgur's upload page in your browser and paste it in

After a Catbox upload, a message in the bottom right corner shows the link with an **Open link** button. The link is copied too, and "Open last Catbox link" in the tray menu opens it again until you quit.

If Catbox fails, BetterSnip tries Imgur instead, and the other way around. Each site gets one try, then it stops and tells you why. It can only tell that Imgur failed if the page doesn't open or come to the front within 20 seconds, not if Imgur itself turns the upload down.

Anyone with the link can see what you upload, and without an account you can't delete it from Catbox yourself.

While recording, press **Print Screen** again or **Done** to finish. The video goes on your clipboard as a file, so you can paste it straight into a chat, and is saved in `Videos\BetterSnip`. **Discard** throws it away. **Catbox** finishes it, uploads it in the background and copies the link instead. The red outline and the little bar don't show up in the video (on Windows 10 version 2004 or later). There's no sound.

Videos over 10 MB are shrunk before uploading: at most 1920 pixels on the long side and about 3 Mbit/s at 1080p, or less if a long one wouldn't fit Catbox's 200 MB limit. The video in `Videos\BetterSnip` keeps its full quality.

Also: `Ctrl+Z` undoes the last stroke (or the crop, if you haven't drawn anything), `Enter` or `Ctrl+C` copies, `Esc` cancels.

## Get it

Windows 10 or 11, nothing to install. In PowerShell:

```powershell
git clone https://github.com/ed-slopper/bettersnip
cd bettersnip
powershell -ExecutionPolicy Bypass -File build.ps1
.\BetterSnip.exe
```

It sits in the tray. Right-click it to change the key, start it with Windows, or quit.

## Good to know

- If your key is Print Screen, BetterSnip checks on launch whether Windows is set to open the Snipping Tool with it, and turns that off. It stays off after you quit. To turn it back on: Settings > Accessibility > Keyboard > "Use the Print screen key to open screen capture".
- `Win+Shift+S`, `Alt+Print Screen` and `Win+Print Screen` still work as normal.
- Pictures are never saved to disk; only videos are. Nothing goes online unless you click one of the ↑ buttons.
- The Imgur button waits for the Imgur page to come to the front, then presses `Ctrl+V` for you. If the page isn't in front within 20 seconds, it goes to Catbox instead.
- The key won't work while a program running as administrator is in front, unless BetterSnip is running as administrator too.
