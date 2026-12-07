# Unity Model Tool

A standalone Windows app (`bin\UnityModelTool.exe`) for Unity model files. It does not need Unity, the APK or any
install: it runs on .NET Framework 4.8, which ships with Windows 10 and 11.

- **View**: open a Unity folder (any project, any layout) and double-click a `.prefab`, `.fbx` or `.unity` scene. You
  can also select one and press Enter. It shows the textured model and plays every animation:
  - Left-drag orbits, right-drag pans, the wheel zooms, double-click re-frames.
  - The "Bones" box shows the skeleton.
  - "Add animations…" plays the clips of any `.controller`, `.overrideController`, `.anim` or `.fbx` on the model on
    screen. Use it for prefabs whose controller the game assigns from code.
- **Unity → FBX**: "Export ALL to FBX" or "Export selected to FBX":
  - Each model prefab becomes one `.fbx` in the same folder structure.
  - The FBX holds the mesh(es), skeleton, skin weights, materials and **all** the model's animations, one take per clip.
  - Textures go to a `textures\` folder beside it as PNG. Grim Soul's separate `_AlphaR` alpha is merged into the PNG's alpha.
  - The files are Y-up, 1 unit = 1 m, so Blender, Maya and Unity import them at the right size.
- **FBX → Unity**: "FBX → Unity assets". Each FBX becomes a folder holding:
  - `NAME.prefab`, `Meshes\*.asset`, `Animations\*.anim`, `Materials\*.mat`, `Textures\*.png`
  - an AnimatorController with one state per clip
  - `.meta` files for all of them

  Copy the folder under a project's `Assets\`. Materials use the Standard shader by default. You can pick a template
  `.mat` instead (for example the game's own); then only its textures are replaced: `_MainTex`, plus `_AlphaR` as a
  generated alpha map if the template has that slot.

## Any project layout

Assets are found by guid through their `.meta` files, never by folder. So meshes, clips, controllers and materials can
live anywhere under the opened folder. It reads:
- Unity text assets (Force Text serialization), in both the old and the new (2019+) YAML formats.
- **Prefabs**, including nested prefabs and prefab variants with their overrides (transforms, names, active state,
  meshes, materials, controllers, removed objects and components), and **scenes**.
- **Models** placed directly as FBX (prefabs that are, or contain, a model file) with their import settings:
  - scale
  - material remaps
  - clip splits (`clipAnimations`), including clips cut from separate animation FBX files
- Meshes: plain and compressed `.asset` meshes, and Unity's built-in cube/sphere/capsule/cylinder/plane/quad.
- Materials:
  - the main texture comes from the shader's `[MainTexture]`, `_MainTex`, `_BaseMap` (URP), `_BaseColorMap` (HDRP), or the best-named texture slot
  - the colour comes from `_Color` / `_BaseColor`
  - transparency follows the material, not the texture: shaders that only clip or blend when a material turns it on
    (`_ALPHATEST_ON`, `Blend [_SrcBlend] [_DstBlend]`, URP `_Surface`) stay opaque otherwise
  - effect materials (Transparent-queue shaders such as ghosts and glows) are drawn see-through and glowing, after the
    solid parts; the shader's animated noise and fresnel are not reproduced
- Animation:
  - AnimatorControllers (blend trees, sub-state machines, override controllers) and legacy Animation components.
  - `.anim` clips: generic ones (position, quaternion and euler curves) and humanoid ones (muscle curves, solved to
    bone rotations with the model's humanoid Avatar). FBX takes work too.
  - Timelines: a PlayableDirector's tracks add their clips to the Animator each track is bound to (lobby and
    showcase animations).
  - Clips bind from the Animator's node, or from the node under it where their paths resolve (for Animators placed
    above the rig).
- FBX files can be binary (any version) or ASCII.

When a prefab's Animator has no controller, the game assigns one from code, and nothing in the files names it. The tool
then guesses:
- It considers the controllers whose clips fit the skeleton.
- It picks the one set on another prefab built from the same meshes (the game's unit prefab), else one whose name
  matches the prefab, mesh or avatar (one that some prefab uses wins a tie), else the only one that fits.
- If neither works, it uses a small set of loose clips that fit.
- Otherwise it guesses nothing and the log lists the candidates. Use "Add animations…" to pick one.

Humanoid clips play the way Unity plays them without root motion and without IK. Not reproduced:
- foot/hand IK goals
- arm/leg twist sharing
- clip mirroring
- retargeting a humanoid FBX take onto a differently named rig: FBX takes are matched by bone name

Exported FBX files hold the solved bone animation, so they play in any tool without an Avatar.

What doesn't carry over:
- shader effects (frost, tint, glow, dissolve)
- blend shapes
- animator states and transitions (FBX has none)
- particle systems (not simulated, so spawn bursts, sparks and auras made of particles don't show) and colliders

## Command line

```
UnityModelTool.exe --export <unity folder> <output folder> [prefab or sub-folder]
UnityModelTool.exe --import <output folder> <file.fbx>... [--template <material.mat>]
UnityModelTool.exe --render <model.prefab|model.fbx|scene.unity> <out.png> [--root <unity folder>] [--clip NAME|N]
                   [--time S] [--yaw DEG] [--only NODE] [--add <controller|anim|fbx>]
UnityModelTool.exe --dump <model.prefab|model.fbx|scene.unity> [--root <unity folder>]   (prints the hierarchy)
UnityModelTool.exe --humancheck <avatar.asset>...   (checks the humanoid maths against the Avatar's own T-pose)
```

A log goes to `<output folder>\unity-model-tool.log`.

## Building

`build.cmd` compiles `src\*.cs` with the .NET SDK's C# compiler (SDK 5 or newer) against the .NET Framework that
Windows already has. The output is the single file `bin\UnityModelTool.exe`, which you can copy to any PC.

Source files:
- `UnityYaml`: Unity YAML parser
- `UnityReader`: mesh, material and clip → scene
- `PrefabBuilder`: prefab, nested-prefab and scene instancing
- `ModelAsset`: FBX placed as a Unity model, with its `.meta` settings
- `Primitives`: Unity's built-in meshes
- `ClipGuess`: controllers for Animators set up from code, and "Add animations…"
- `Timeline`: clips of Timeline (.playable) tracks
- `Humanoid` / `HumanClip`: Avatar + muscle clips → bone animation
- `FbxIO`: FBX binary writer, binary + ASCII reader
- `FbxExporter` / `FbxImporter`: scene ↔ FBX
- `UnityWriter`: scene → Unity assets
- `Viewer`: WPF 3D view with CPU skinning
- `MainWindow`
- `App`: entry point and command line
