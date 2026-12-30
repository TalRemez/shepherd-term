# Shepherd Term landing page

A single static page (`index.html`, `style.css`, `main.js`, `assets/`). No build step, no frameworks, and nothing is loaded from third parties: no CDNs, web fonts, analytics or trackers. A Content-Security-Policy meta tag (`default-src 'self'`) enforces that, so any external URL you add for scripts, styles, images or media will be blocked.

Once GitHub Pages is enabled it is served at **https://talremez.github.io/shepherd-term/**.

## Preview locally

From the repo root:

```powershell
python -m http.server -d site 8080
```

Then open http://localhost:8080/. (Opening `index.html` straight from disk works too, but the copy buttons fall back to `execCommand` outside `http://localhost`/`https`.)

## Deploy with GitHub Pages

`.github/workflows/pages.yml` uploads `site/` with `actions/upload-pages-artifact` and publishes it with `actions/deploy-pages`, on every push to `main` that touches `site/**` (or the workflow) and on a manual run (*Actions → Pages → Run workflow*).

**Before the first run, a repo admin must enable Pages:** *Settings → Pages → Build and deployment → Source: **GitHub Actions***. Until then the deploy job fails. After that, push to `main` or run the workflow by hand.

The OpenGraph/Twitter tags and `<link rel="canonical">` use absolute URLs under `https://talremez.github.io/shepherd-term/`. If the site moves (custom domain, renamed repo), update them in `index.html`.

## Media to drop in

| File | Used for | Notes |
|---|---|---|
| `assets/teaser.mp4` | Hero video (`<video autoplay muted loop playsinline>`) | Not in the repo yet. 16:9 (e.g. 1920×1080 or 1280×720), H.264, no audio track, ideally under ~4 MB and 10–20 s so it loops cleanly. Until it exists the poster is shown instead. Don't record a real machine with personal paths, usernames or secrets on screen. |
| `assets/teaser-short.gif` | Optional: README / social posts | Not referenced by the page. Keep it small (< 3 MB). |
| `assets/teaser-poster.svg` | Video poster and fallback image | A generic SVG mockup (3 panes: working, needs you, idle). To use a real frame instead, add `assets/teaser-poster.png` (or `.jpg`, 16:9) and change the `poster` attribute and the fallback `<img src>` in `index.html`. |

The video is muted, has a Pause/Play button, and doesn't autoplay for visitors who prefer reduced motion. If the mp4 is missing or fails to load, `main.js` swaps the video for the poster image.

## Images

`assets/sheep.svg` (favicon and nav logo) and `assets/og.png` (1200×630, the social preview) are copies of the brand assets in `assets/brand/` at the repo root (`sheep.svg`, `og.png`). Update them there and copy them over.

The inline SVG illustrations in `index.html` are hand-written. They use made-up, generic content (`~/projects/shop-api`, user `dev`); keep it that way rather than using screenshots of a real machine.

## Accessibility notes

- Agent states are never shown by color alone: working = blue + spinner (⟳), needs you = red + **!**, idle = dark outlined dot, each with a text label.
- Semantic landmarks, a skip link, visible `:focus-visible` outlines, `<title>` on every illustration, `prefers-reduced-motion` turns off animations and video autoplay.
