# Unity Model Tool

A standalone Windows app (`bin\UnityModelTool.exe`) for Unity model files. It does not need Unity, the APK or any
install: it runs on .NET Framework 4.8, which ships with Windows 10 and 11.

- **View**: open a Unity folder and double-click any `.prefab` (or select it and press Enter, or open an `.fbx`). It shows the textured model and plays every
  animation. Left-drag orbits, right-drag pans, the wheel zooms, double-click re-frames. The "Bones" box shows the skeleton.
- **Unity → FBX**: "Export ALL to FBX" or "Export selected to FBX". Each model prefab becomes one `.fbx` in the same
  folder structure, with its mesh(es), skeleton, skin weights, materials and **all** its animations (one take per
  clip). Textures go to a `textures\` folder beside it as PNG (Grim Soul's separate `_AlphaR` alpha is merged into the
  PNG's alpha). The files are Y-up, 1 unit = 1 m, so Blender, Maya and Unity import them at the right size.
- **FBX → Unity**: "FBX → Unity assets". Each FBX becomes a folder holding `NAME.prefab`, `Meshes\*.asset`,
  `Animations\*.anim`, `Materials\*.mat`, `Textures\*.png` and an AnimatorController with one state per clip, all with
  `.meta` files. Copy the folder under a project's `Assets\`. Materials use the Standard shader, or a template `.mat`
  you pick (for example the game's own), in which case only its textures are replaced (`_MainTex`, plus `_AlphaR` as a
  generated alpha map if the template has that slot).

What it reads: Unity text assets (Force Text serialization) with their `.meta` files. That covers prefabs,
meshes (plain and compressed), materials, AnimatorControllers (including blend trees and override controllers),
legacy Animation components, and `.anim` clips: generic ones (position, quaternion and euler curves) and humanoid
ones (muscle curves), which are solved to bone rotations with the model's humanoid Avatar asset. FBX files can be
binary (any version) or ASCII.

Humanoid clips play the way Unity plays them without root motion and without IK. Not reproduced: foot/hand IK goals,
arm/leg twist sharing and clip mirroring. Exported FBX files hold the solved bone animation, so they play in any tool
without an Avatar.

What doesn't carry over: shader effects (frost, tint, glow, dissolve), blend shapes, animator states and transitions
(FBX has none), particle systems and colliders.

## Command line

```
UnityModelTool.exe --export <unity folder> <output folder> [prefab or sub-folder]
UnityModelTool.exe --import <output folder> <file.fbx>... [--template <material.mat>]
UnityModelTool.exe --render <model.prefab|model.fbx> <out.png> [--root <unity folder>] [--clip NAME] [--time S] [--yaw DEG]
UnityModelTool.exe --humancheck <avatar.asset>...   (checks the humanoid maths against the Avatar's own T-pose)
```

A log goes to `<output folder>\unity-model-tool.log`.

## Building

`build.cmd` compiles `src\*.cs` with the .NET SDK's C# compiler (SDK 5 or newer) against the .NET Framework that
Windows already has. The output is the single file `bin\UnityModelTool.exe`, which you can copy to any PC.

Source: `UnityYaml` (Unity YAML parser), `UnityReader` (prefab/mesh/material/clip → scene), `Humanoid` / `HumanClip`
(Avatar + muscle clips → bone animation), `FbxIO` (FBX binary
writer, binary + ASCII reader), `FbxExporter` / `FbxImporter` (scene ↔ FBX), `UnityWriter` (scene → Unity assets),
`Viewer` (WPF 3D view with CPU skinning), `MainWindow`, `App` (entry point and command line).
