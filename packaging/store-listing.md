# CharmDesk — Microsoft Store listing copy

Draft copy for the Partner Center product listing. Trim/adjust to taste before pasting in.

## Description (main listing field, 10,000 char limit)

Little pixel-art charms that hang off the edge of your desktop — and swing like the real thing.

Phone charms and bag charms are everywhere right now. Your desktop, the one screen you stare at
all day, doesn't get to have any. CharmDesk fixes that: pin a tiny charm to the top of your
screen and it hangs there quietly, ready to be grabbed.

Every charm runs on a real 2D pendulum-spring physics simulation — not a looping animation.
Grab it with your mouse, pull it, let go, and it swings and settles like an actual object on a
string, with momentum that carries over naturally from the drag. Click it for a quick bounce,
double-click for a spin, or just leave it be and it'll sway on its own every so often.

WHAT'S IN THE BOX
• A small starting collection of charms — a live-clock charm, a gilded evil eye, a friendly ghost
• A Charm Library to browse, preview, and switch between them
• A Charm Manager to import your own PNG art and tune its physics, personality, and size on
  live sliders — no code, no rebuild
• Import and export charms as shareable .zip packs
• Four charm "personalities" (Default, Playful, Gentle, Dramatic) that change how a charm
  reacts to clicks and drags
• Lives quietly in the system tray — show/hide, switch charms, or reset position anytime
• A sleep timer: have your PC sleep or shut down later, always with a one-minute countdown you
  can cancel

BUILT TO STAY OUT OF YOUR WAY
CharmDesk's overlay is genuinely click-through everywhere except the charm itself, so it never
steals a click meant for your desktop or the app underneath it. It's a small, lightweight
background utility, not a resource hog.

YOUR DATA STAYS ON YOUR DEVICE
No accounts, no analytics, no ads. Your settings and charms are stored on your PC and are never
uploaded. Full privacy policy: https://organic42.github.io/CharmDesk/privacy-policy.html

## Short description / tagline (~100 chars, for surfaces that show a one-liner)

Pixel-art desktop charms with real pendulum physics — grab, swing, and collect them.

## Search terms (up to 7, ≤30 chars each)

- desktop charm
- pixel art
- desktop pet
- physics toy
- desktop customization
- keychain
- fidget

## Release notes / "What's new" (v1.0.2)

First Microsoft Store release: physics-based desktop charms, the Charm Library and Manager, charm
personalities, pack sharing, a sleep and shut-down timer, and Start with Windows.

## Category suggestion

Personalization (primary) — Utilities & tools (secondary, if offered)

## Age rating note

No violence, no user-to-user communication, no content shared online, no location or personal data
collected, no ads. Answer the IARC questionnaire on that basis; it should rate for all ages. If you
add the tip jar later, answer "yes" to digital purchases.

## Copyright and trademark info field

© 2026 Sarthak Wage. All rights reserved.

## Screenshots

Upload the four 1920x1080 images in `packaging/screenshots/`, in order. The Store needs at least
one, and rejects anything smaller than 1366x768.

## Why the app needs runFullTrust (Submission options asks for this)

CharmDesk is a classic Windows desktop app (WPF, .NET) packaged as MSIX, and runFullTrust is
required for any packaged desktop app to run. It uses it to draw a transparent, click-through charm
window over the desktop, to show a system tray icon, and, only when the user schedules it, to ask
Windows to sleep or shut down after a one-minute countdown they can cancel. It does not run as
administrator, install services or drivers, or change system settings.

## Notes for certification (paste into Submission options)

No account or sign-in is needed.
1. After launch, a small charm hangs from the top right of the main screen. Drag it and let go to
   see it swing. There is no main window: the app lives in the system tray, near the clock.
2. Right-click the charm, or the tray icon, for the menu: Charm Library, Settings, and Exit.
3. Clicks anywhere around the charm go to the windows behind it, by design.
4. "Sleep Later" and "Shut Down Later" only act after a one-minute countdown with a Cancel button.
   Cancel is the default. A pending timer is dropped when the app exits.
5. "Start with Windows" is off by default and uses the Windows StartupTask API.
