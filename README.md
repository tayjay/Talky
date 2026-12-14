# Talky - Player Action Animations

![GitHub Release](https://img.shields.io/github/v/release/tayjay/Talky?include_prereleases)
![GitHub Downloads (all assets, all releases)](https://img.shields.io/github/downloads/tayjay/Talky/total)

![LabAPI](https://img.shields.io/badge/LabAPI-2.0.0-blue)
![EXILED](https://img.shields.io/badge/EXILED-10.0.0--beta1-red)
![Harmony](https://img.shields.io/badge/Harmony-2.4.3-green)

## Installing

1. Stop the server and back up your Talky configuration. Move any older Talky assemblies outside the plugin directories.
2. Make sure a single copy of `0Harmony.dll` 2.4.3 is available before Talky loads. Use the copy supplied with your matching EXILED installation, or put it in `LabAPI\dependencies\global` for LabAPI.
3. Install the same `Talky.dll` in **one** location. Use `LabAPI\plugins\global` for LabAPI or `EXILED\Plugins` for EXILED. The core and EXILED adapter are embedded.
4. Start the server and look for `Was enabled.` and a look-sync mode of `StockHarmony` or `CedModFakeSync`. If the active sync method is incompatible, Talky disables head movement and logs the reason. Facial animation can continue.

## Features
- Speech volume drives facial expressions and head movement. A change between quiet and loud must last 75 ms before the expression switches.
- Talky skips emotion updates for MTF and Chaos models. SCP-953 follows its current disguise, so a visible human face still animates.
- Server-Specific setting for `Default Emotion` to be displayed when not speaking.
- Keybind for triggering a "Grab Animation" visible to other players.
- Config includes Translation options to customize the plugin for your players.
  <img width="1381" height="310" alt="Screenshot 2026-06-07 110512" src="https://github.com/user-attachments/assets/5baf3152-cc97-4ec9-bc21-1f2272a4d3be" />

## Examples
https://github.com/user-attachments/assets/35585a2a-e90b-49e4-80f3-b2c02f975b3b

https://github.com/user-attachments/assets/b3c1d5e1-be68-4c4d-ad11-eed4b7561870

