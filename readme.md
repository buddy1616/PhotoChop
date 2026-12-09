# CHOP

CHOP is a Windows desktop editor for layered RGBA images with editable operations and a scriptable command engine.

## Build and run

Install the .NET 10 SDK. On Windows, open `CHOP.slnx` in Visual Studio, select **CHOP Desktop** in the startup dropdown, and press **F5**. If Visual Studio has remembered a different startup project, right-click **PhotoChop** in Solution Explorer and choose **Set as Startup Project**. The `CHOP.CLI` console project requires a script argument.

You can also run these commands from the repository root.

```sh
dotnet build CHOP.slnx
dotnet test CHOP.slnx
dotnet run --project PhotoChop.csproj
```

The solution also cross-builds on Linux. Run the WPF application on Windows with the .NET 10 Desktop Runtime. The CLI and automated tests run headlessly on Windows and Linux. On Linux, Skia uses Fontconfig for locally installed fonts.

## Desktop workflow

Create a document with **File → New**. Set width and height in pixels, inches, or millimeters, and resolution in pixels/inch or pixels/cm. CHOP converts physical sizes to pixels and records the resolution in native saves and PNG exports. New documents start with **Group 1** containing **Layer 1**. Import a PNG with **File → Import PNG** to add a raster layer, or to open the PNG as a new document when no document is open.

The Layers panel lists the topmost layer first. Drop near a row edge to reorder or on the center of a group to move a layer into it. Drop onto a row outside the group to move a layer out. Click the group triangle to expand or collapse it. The eye toggles visibility and the lock prevents editing. Opacity and blend mode are above the list. Double-click a layer or group to rename it and edit its effects. Double-click a fill layer to pick its solid color. Use the row context menu to rename or edit effects. It also offers Bake Layer or Bake Group, which rasterizes the result and keeps the original name. Toggle a row’s transform control to bypass its unbaked transforms, adjustments, and filters. A group toggle bypasses the group’s own shared edits while preserving each child’s transforms, adjustments, and filters. The layer toolbar has buttons for adding a raster layer, creating a group, masking, and deleting. Drop a row on either add button to duplicate it, or on the trash button to delete it. **Edit** contains transform, text, and shape commands for the selected item. **Image → Adjustments** contains brightness/contrast, hue/saturation, and opacity. Use **Filter** for grayscale and Gaussian blur. Adjustment and text dialogs preview changes on the canvas by default. Hue / Saturation uses the same hue spectrum as the color picker. Gaussian and Motion Blur are under **Filter → Blur**.

**Mask** adds a white mask to the selected layer or group. Click the row's mask control to switch between editing the mask and editing the layer. Paint black or use Eraser to hide pixels. Paint white to reveal them. Intermediate values give partial opacity. A group mask applies to the composite of all children. Alt-click the mask button to see the grayscale mask alone. Drop a layer on the mask button to add a mask. Its context menu controls visibility, deletion, baking, copying, and pasting. Merge and flatten bake a composite onto a raster layer after confirmation. Merging requires adjacent sibling layers and can change blends that depend on the backdrop. Ungroup requires a visible group with default transform, normal blending, full opacity, and no effects or mask.

Use the tools on the left and adjust brush or shape options above the canvas. Set foreground and background colors at the foot of the Tools panel with the color picker and its hue spectrum. The Selection tool supports normal, fixed-ratio, and fixed-size marquees. Drag inside an existing selection to move its outline. Shift adds to the selection and Alt subtracts. **Select → Modify** expands or contracts it, and **Select → Color Range** samples directly from the active document pane and can add matching pixels to or subtract them from the existing selection. With the Move tool, drag inside a selection to pick up pixels. They stay floating through later drags and commit when deselected or when another pixel edit needs a committed layer. The Lasso selects freeform or polygonal regions. Bucket fills connected pixels, Magic Wand selects them, and Masker paints a layer mask with its own color palette. Delete clears selected pixels. Use the **Chop** tool to trim the canvas. A gesture records a single completed command. The wheel zooms. Shift + wheel pans vertically, and Ctrl + wheel pans horizontally.

Drag document tabs between docked panes or outside the main window to float them. **Window** also offers document splitting, floating, minimizing, maximizing, and reopening a minimized document. **Image → Canvas Size** changes the bounds and anchors the artwork without scaling it. **Image → Image Size** scales the artwork and accepts percentages or physical dimensions. **Edit → Transform** contains scale, flips, fill, and selection stroke. Scale and flip affect selected raster pixels when a selection is active. Whole-layer scale and flip use canvas coordinates. Layer-level spatial operations compose into a single editable Transform property. Scale uses a nine-point anchor. Free Transform, Rotate, and Skew have interactive handles. Whole-layer operations remain editable. Each document has its own scrollbars, zoom, pan, rulers, and guides. Right-click a ruler to choose pixels, inches, or millimeters. Drag from a ruler to add a guide. Guides and marquee edges snap to each other. The View menu controls guide visibility, locking, clearing, and color. Ctrl+semicolon toggles guides and Ctrl+R toggles rulers. Commands follow the active document. **Navigation** shows its viewport above Layers and History. Drag a History entry to reorder it or right-click to enable, disable, or move it. Commands whose prerequisites are missing after a history edit are shown as skipped. The two tool sections can be docked independently. Configure Tools controls their order and visibility. Use the pin control to auto-hide a docked panel and **Window** to restore it or reset the workspace. Layout and preferences are stored under the current user's local application data in `CHOP`. Preferences include ruler units and centers and the artwork and mask palettes.

Open [the editable sample](examples/phase-one.chop) from the File menu to try text, shapes, paint, groups, transparency, and a hue effect.

**Edit** includes clipboard copy and paste for pixels and system bitmap images, full-layer Fill, and destructive Stroke. Layer and group effects include Stroke and Drop Shadow. An Effect Layer adjusts the composite of the siblings below it in the same group or at the same root tier. Bit Crush samples pixel blocks. **Image → Image Rotation** provides whole-image rotation and flips, with reset and raster bake options. Baking rasterizes artwork layers and groups while retaining top-level Effect Layers.

| Shortcut | Action |
| --- | --- |
| Ctrl+N / Ctrl+O | New / Open |
| Ctrl+S / Ctrl+Shift+S | Save / Save As |
| Ctrl+Shift+Alt+S or Ctrl+Shift+E | Export PNG |
| Ctrl+W | Close document |
| Ctrl+Z / Ctrl+Y | Undo / Redo |
| Ctrl+D | Deselect and commit floating pixels |
| Ctrl+C / Ctrl+V | Copy / paste pixels |
| G / W | Bucket / Magic Wand |
| Ctrl+G | Group selected layers |
| Delete | Clear selected raster pixels |
| X | Swap foreground and background |
| Ctrl++ / Ctrl+- or mouse wheel | Zoom |
| Ctrl+0 / Ctrl+1 | Fit / 100% physical pixels |
| Middle drag or Space + left drag | Pan |
| V / B / E / M / I / T | Move / Brush / Eraser / Selection / Eyedropper / Text |

## Photoshop PSD import

**File → Import → Photoshop PSD** opens a PSD as a new editable document. **Photoshop PSD (Flattened)** reads the saved composite for appearance fidelity. The flattened option requires a PSD saved with a composite. Save the imported document as a `.chop` project.

The importer preserves raster layers and groups, clipping, raster and vector masks, common Photoshop blend modes, resolution, guides, named extra channels, and native RGB, Grayscale, or CMYK samples at supported depths. It stores the source ICC profile for preservation. Photoshop text, Smart Objects, and vector shape content can use saved raster data. Unsupported adjustment layers, styles, or blend behavior are reported in import notes. The standard PSD reader supports raw, PackBits RLE, ZIP, and ZIP prediction. PSB and Photoshop multichannel mode are outside the supported format.

Format references include the [Adobe Photoshop File Format Specification](https://www.adobe.com/devnet-apps/photoshop/fileformatashtml/) and the [psd-tools PSD structures](https://github.com/psd-tools/psd-tools/tree/main/src/psd_tools/psd).

## CLI and command replay

Export the active document's recorded commands from **Command Log → Export script**. Use **Copy selected** to copy the commands for selected rows in execution order. A complete recording includes the initial document and its inputs, including imported PNGs. A selected range or a recording with gaps needs the corresponding starting state. Clear display hides earlier log entries. Export still includes those entries. **Export script with outputs** includes Save and Export as replayable commands and replaces their paths with required parameters named `output1`, `output2`, and so on. **Export script** records the edits without output commands.

Run the checked-in [create](examples/create-sample.json) and [edit](examples/edit-sample.json) scripts from the repository root. The command lines below use a POSIX shell or PowerShell 7.3+.

```sh
dotnet run --project CHOP.CLI -- run examples/create-sample.json 'project="generated.chop"' 'png="generated.png"'
dotnet run --project CHOP.CLI -- run examples/edit-sample.json 'input="examples/phase-one.chop"' 'project="edited.chop"' 'png="edited.png"'
```

The script is a JSON array of command objects with `name`, optional `target` (a stable layer ID), and `args`. Replace a whole value with `{"$param":"name"}` and pass `name=JSON` as a CLI argument to reuse a macro with new inputs. A native file can be opened by path or embedded bytes. A PNG can be imported by passing `{"id":"photo","name":"Photo","path":"input.png"}` to `layer.importPng`. Use a base64 `png` value in place of the path for a self-contained script. A command error exits the CLI with its command number and an error message.

| Action | Command and arguments |
| --- | --- |
| Import a Photoshop document | `document.importPsd` with `{ "id":"art", "path":"source.psd" }`. Set `flattened` to `true` to import the saved composite. Use base64 `data` in place of `path` to embed the PSD. |
| Import PNG, JPEG, or WebP as a document | `document.importImage` with `{ "id":"photo", "name":"Photo", "path":"input.webp" }` |
| Import an image as a layer | `layer.importImage` with the same arguments and optional `parent` |
| Paste an image file | `layer.pastePixels` with `{ "id":"paste", "name":"Pasted", "path":"input.png", "x":10, "y":20 }` |
| Add a linked Chop Layer | `layer.createChop` with `{ "id":"linked", "name":"Linked", "snapshot":{ "sourcePath":"source.chop" } }` |
| Re-bake or replace a linked Chop Layer | `layer.rebakeChop` with the layer ID as `target` and `{ "sourcePath":"source.chop" }` as its arguments |
| Export PSD | `document.export` with `{ "path":"output.psd", "format":"psd" }`. The default `flattenLayers:true, keepLayersSeparate:true` bakes each layer separately. Set `keepLayersSeparate:false` with flattening enabled for one merged layer. Set `flattenLayers:false` for editable export, which preserves compatible solid fills, basic shapes, masks, and selected styles and rasterizes unsupported features. PSD export uses 8-bit RGB. |
| Export PNG, JPEG, WebP, or SVG | `document.export` with `{ "path":"output.webp", "format":"webP" }`. Supported format values are `png`, `jpeg`, `webP`, and `svg`. Omitting `format` exports PNG. |

The command log records changes made from mouse, keyboard, and menu commands. Clipboard edits record the image or mask payload, so a replay can use those pixels without an operating-system clipboard. For scripts written by hand, inputs can be paths or embedded bytes. Layer commands that read paths capture their inputs so history edits can replay them even if the source file has changed.

## Architecture and format

- `CHOP.Core` owns documents, layer trees, effects, command validation, history, script execution, and native files. It has no Windows or GUI dependency. Every desktop change to document state or generated document output must execute a shared command so it can be recorded and replayed by `chop run`.
- `CHOP.Rendering` implements the raster backend with SkiaSharp. Immutable source buffers and cached effect nodes keep rendered pixels separate from editable content. An effect evaluation references its input node, and the UI evaluates composites on a worker and reuses them during viewport navigation.
- `PhotoChop.csproj` builds the `CHOP.Desktop` WPF application. The desktop and `CHOP.CLI` share the command dispatcher and renderer.
- `CHOP.Tests` covers command validation, editing, rendering, native persistence, and CLI replay.

A `.chop` file is a ZIP container with a version 8 `manifest.json`, embedded `pixels/<layer-id>.rgba`, and optional mask and pixel edit resources. CHOP also opens versions 1 through 7 and merges enabled legacy spatial edits into one transform. The manifest records guides in whole-pixel document coordinates. The manifest specifies sRGB canvas dimensions, document ID and metadata, layer order and hierarchy, content and parameters, and resource dimensions and relative entry paths. Pixel resources use row-major straight-alpha RGBA8. Saving writes a sibling temporary file and replaces the destination after the ZIP is complete.

Phase 1 uses CPU compositing, binary pixel selections, and raster snapshots for undo. History retains up to 250 states with a 384 MiB shared raster budget, plus the latest state. Complex transformed effects must fit the renderer's image size limits. Editable text uses the bundled Liberation Sans by default. Click existing text with the Text tool or double-click its layer to edit the text, font, size, and color. Other fonts depend on what is installed on the rendering machine.

## Layout layers

Use **Layer → New → Layout** to plan a room or site. The group fits the canvas and sets the drawing scale in feet, inches, meters, centimeters, or millimeters. Select the group or one of its objects to add a **Layout Object** from the same menu or the Layers pane’s **+** button. Select a layout layer to activate the Layout tool. Drag an object to move it, or drag a line’s endpoint to reshape it. Object edges snap to each other and to guides. Double-click an object or press Enter or Ctrl+T to open properties. Layout Objects use the group scale and keep their bounds inside the group. Their labels stay in sync with their layer names. Layout property edits preview on the canvas before applying. Changing units preserves the physical dimensions, corner radii, and buffer radii. Layout groups can be rectangular, rounded, circular, elliptical, or polygonal. Objects can add dotted clearance buffers that participate in edge snapping. A layout can include an outside stroke and shadow. **Crop Canvas to Layout** uses the bounds of the outside stroke.

Layout scripts use `layout.createGroup`, `layout.createObject`, `layout.update`, `layout.line`, and `layout.crop`. The layer context menu’s **Bake New Layer** uses `layer.bakeNew` to create a raster copy above the selected layers. Free Transform and Scale have corner and edge handles and constrain proportions by default. Hold Shift while dragging an edge to resize only that axis. Layout groups always retain their proportions.

Shift-click with a painting tool to draw a straight stroke from the last endpoint on the same layer or mask. In Content-Aware Fill, Shift-click connects the sampling brush to its previous endpoint. The Layers context menu can copy an effect stack and append compatible effects to a different layer.

## Puppet layers

Choose **Layer → New → Puppet**. Use **Convert to Puppet Part** on an existing raster, shape, path, text, or CHOP layer to place editable artwork in the rig. Add interchangeable artwork with **Add as Puppet Artwork Variant**. Parts can be reordered in Layers independently of their joint parents.

Double-click the puppet in Layers to open **Puppet Properties** to switch between Rig and Pose, hide canvas handles, capture a rest pose, or manage named poses. Double-click a part to set its parent, adjust its pivot and attachment, set locks and rotation limits, enter transforms, or switch artwork. Right-drag a joint to rotate it in either mode. Shift snaps to 45° increments. Left-drag repositions a pivot in Rig mode. In Pose mode, left-drag translates a joint or the entire puppet when dragging a root. Free Transform, Scale, and Rotate also work directly on parts and respect joint limits and locks. A released gesture creates one history entry. Overlays appear only in the editor.

Scripts can use `puppet.create`, `puppet.wrap`, `puppet.reparent`, `puppet.configure`, `puppet.joint`, `puppet.addVariant`, `puppet.variant`, `puppet.pose`, and `puppet.options`. Native files preserve joints, artwork variants, and poses. Duplicating a puppet remaps its part, parent, and variant IDs. Simple raster poses can use dirty-region compositing on CPU or GPU. More complex stacks use the standard compositor.

Use **Copy Transform** and **Paste Mirrored Transform** in the Layers context menu to mirror motion left to right. For puppet parts, the paste reflects horizontal movement and rotation relative to each joint’s saved rest pose, or its neutral rig position if a rest pose has not been saved. For ordinary layers, mirroring uses the local coordinate origin. Paste affects the current keyframe and is available to scripts as `layer.pasteMirroredTransform`.

## Timeline

Open **Window → Timeline** to dock the timeline below the canvas. Documents with multiple keyframes open with it visible. Set the keyframe count, transition frames between each pair of keys, and playback FPS, then click **Apply**. Diamonds mark keyframes on the timeline. Scrub with the slider or use **Play**, **Stop**, the first/last frame buttons, and **Loop**.

Edit on a keyframe to capture visibility, opacity, fill opacity, effect enablement, layer transforms, and puppet joint transforms. Transition frames interpolate opacity and transforms. Visibility and effect switches take effect at the next keyframe. Starting an edit while viewing a transition returns to the preceding keyframe. Artwork, masks, and layer structure are shared across all frames.

Use **File → Export → Animated WebP** to export the entire timeline at the document’s FPS. The project saves the Timeline **Loop** setting, and animated WebP and GIF use it when exporting. Frames use lossless compression and preserve transparency. Scripts can use `document.export` with format `AnimatedWebP` and an optional `loop` boolean.

Existing projects open with a single frame and gain an explicit timeline when saved. Animated projects reopen on the first keyframe. Scripts can use `timeline.configure` with `keyFrames`, `transitionFrames`, and `framesPerSecond`, and `timeline.seek` with a zero-based keyframe index. Recorded edits include their keyframe for replay.

Puppet Properties offers **Live preview** for local transforms. Interactive transform tools offer the same toggle in the context toolbar. Preview changes stay temporary until Apply. When adding an editable operation that can render a temporary result, include a Live preview option.

### Additional animation and lighting controls

- **File → Export** offers GIF for the current keyframe and Animated GIF or MP4 for the full timeline. GIF and MP4 use FFmpeg on PATH. GIF supports binary transparency. MP4 uses H.264, composites transparency against black, and mixes visible audio layers into an AAC track starting at frame one.
- **Layer → New → Audio** embeds MP3 and WAV assets in the document. Double-click an audio layer to enable a spectrum visualizer, scrub the source time, choose frequency colors and value steps, set the high-pass and low-pass display cutoffs, and show bars above or below the baseline. The graph reserves a column for every configured frequency band and a row for each value step. Its footprint stays fixed as the spectrum changes, including when followed by Replicator. Source time is keyed and interpolates between keyframes. Visualizers use FFmpeg on PATH and accept ordinary layer masks and effects. Use **Add to timeline** to show a scrollable waveform track and hear the clip during timeline playback. Set its timeline start in seconds and use **Chop** to trim the audio non-destructively. Zoom and scroll the Chop waveform to place trim markers precisely. In the timeline, right-click a sample to slice it at the cursor, merge contiguous selected samples, add fades, or delete it. Ctrl-click extends or toggles the selection on one track. Drag samples to move them or drop below the track to create another row. Alt-click a fade handle to cycle linear, logarithmic, and exponential curves. Attached spectrum visualizers follow their samples during timeline playback. Copy and paste samples on the same source layer with Ctrl+C and Ctrl+V. Paste follows the selected sample or uses the playhead and creates a track when the destination overlaps. The timeline wheel zooms, Ctrl+wheel scrolls horizontally, and Shift+wheel scrolls the track list. Right-click the keyframe ruler to insert or delete a keyframe. With overlapping tracks from the same audio layer, the first active track drives that layer's visualizer. Existing MP4 audio mixing follows its original export behavior.
- Set timeline duration in seconds or minutes. PhotoChop retains existing keyframes and adjusts transition frames and playback FPS to represent the entered duration.
- **Layer → New → QR Code** creates an editable code layer. Enter content, choose square or dotted modules, and set the background, code color, corner radius, and padding. Optionally reserve a center filled with the background color, at 10–40% of the code width. Audio, QR, and Puppet property edits save automatically. QR codes use high error correction. Scan the finished artwork after adding effects or a logo.
- Automation uses `layer.importAudio`, `audio.visualizer` (with `settings` and optional `time` in seconds), `audio.time` (seconds), `layer.create` (kind `qrCode`), and `qr.settings` (with `content` and `blankCenter`). Set duration with `timeline.duration` (seconds). Edit audio placement with `audio.clip` using `onTimeline`, `position`, `trimStart`, and optional `trimEnd` (seconds). Replace the non-destructive sample list with `audio.samples`.
- Alt-drag a puppet limb or joint to pose its chain with inverse kinematics. Puppet Properties offers **Edit Mesh on Canvas** for raster artwork. Drag the nine handles to deform the artwork and press Esc to exit. Mesh deformation is keyframeable. Physics simulation is not included.
- The **Lighting** tab beside Navigation and Info shows the global gradient. Move the sun with the Move tool to preview angle and altitude changes or position a point light. Point lighting evaluates the light direction at each layer's center. Both settings use CPU rendering when the GPU cannot represent the custom lighting.
- The Effects list includes Extrude and Noise. Choose Monochromatic, Color, or Film Grain in the Noise settings. Noise is also accessible from **Filter → Noise**.

**Filter → Knead** opens a live raster distortion preview with Push, Pinch, Expand, and Swirl brushes. Scroll to zoom, middle-drag to pan, and use Undo Stroke or Reset to revise the preview. The preview shows the active layer’s raw pixels. Effects and the rest of the document render again after Apply. Apply changes within the current pixel selection as one undoable edit. The `layer.knead` command records the brush modes, radii, strengths, and paths for script replay.

## Interactive Move and Transform

Move drags all selected layers together. If a group and its child are selected, the child follows the group once. Arrow keys nudge by one pixel. Shift+arrow nudges by ten pixels. The same keys move the preview during Free Transform. With one raster layer and an active pixel selection, arrows move the floating selection.

Whole-layer dragging reuses a cached ghost and moves raster content on mouse-up. Further brush strokes can extend the raster into the uncovered canvas. Layer Properties still controls non-destructive positioning. An eligible floating selection on a topmost normal raster layer uses a cached cutout and underlay. Repeated drags reuse the same source. Final raster changes occur when the floating selection is committed. Layers with blend, mask, effects, clipping, or color dependencies use the composited preview.

**Help → Run Move Gesture Benchmark** measures whole-layer and rectangular, irregular, and repeated floating selection gestures separately from the standard rendering benchmark. Its desktop viewport measurement submits offscreen WPF frames. The headless `chop benchmark-move` variant measures preparation and pixel commitment without WPF.

Free Transform, Scale, and Rotate transform layer content through `layer.warpPixels`. This can rasterize editable vector and text layers. Layer Properties provides non-destructive transforms. Preferences has a sidebar for navigating its settings and a tool cursor size control under Interface.

## Rendering diagnostics and baseline

Open **Help → Rendering Diagnostics** to collect samples. Closing it disables collection. **Live charts** shows the last two minutes for a selected metric, sampled once per second while the window is open. For recorded events, choose interval timing, sample or transfer rates, or cumulative statistics. Idle intervals leave gaps in timing averages. **Totals** and **Benchmark** retain the detailed reports. The report covers document and layer timings, CPU effect work, cache activity, GPU texture transfers and memory estimates, backend selection, bitmap conversion, and viewport redraws. Layer times are inclusive and can overlap their child or effect timings. OpenGL 3.3 timer queries are polled on subsequent renders and the report separately shows CPU submission and readback (including wait and transfer). With diagnostics closed the renderer does not issue the extra profiling flush. The viewport rates and latencies measure WPF drawing callbacks, before screen presentation. Texture and Skia memory estimates can overlap and do not describe free VRAM.

Use **Help → Run Rendering Benchmark** to run the shared workload on three generated documents. It measures CPU and GPU-requested runs separately, reports actual backend and fallback per scenario, and adds the latest results and metric breakdowns to Rendering Diagnostics. The benchmark uses its own renderer and GPU context, including when the GPU preference is off. It creates no editor tabs or history entries. Close the progress window to cancel after the current work item. The offscreen 800 × 600 WPF draw approximates viewport costs before screen presentation. First-render GPU timing includes context startup.

Run `dotnet run --project CHOP.CLI -c Release -- benchmark-render` for the deterministic headless CPU version. Register new acceleration and rendering scenarios in `CHOP.Rendering/RenderBenchmarkWorkload.cs` so both benchmark entry points exercise them. Include fallback cases for new GPU eligibility rules and expose new diagnostic counters in the results. It emits JSON with dimensions, render times and diagnostic breakdowns. Each fixture has five layers and uses color overlay, brightness and contrast, Gaussian blur, drop shadow, and hue and saturation. It reports the first render after a separate warm-up, the median of five consecutive renders with reused renderer caches, and the median of five renders with varying brightness.

| Canvas | First render | Warm median | Effect-edit median |
| --- | ---: | ---: | ---: |
| 512 × 384 | 57.7 ms | 10.8 ms | 18.4 ms |
| 1536 × 1024 | 279.8 ms | 80.8 ms | 109.1 ms |
| 3072 × 2048 | 1002.4 ms | 316.9 ms | 420.0 ms |

Baseline captured on Linux with an Intel Xeon Platinum 8573C in the managed workspace. It excludes WPF, GPU transfers, and hardware GPU execution. This phase leaves the rendering algorithms and GPU eligibility unchanged. Image processing and styles remain on the CPU. Run the diagnostics window on Windows to baseline the existing GPU path before comparing optimizations.

### GPU cache and resource budgets

**Edit → Preferences → Performance** sets the texture cache and Skia resource cache limits in MiB. A value of 0 chooses a conservative automatic limit using driver-reported available memory when supported by the active OpenGL adapter. Drivers without such a query use a 64 MiB texture-cache budget and a 128 MiB Skia-cache budget. Reported available memory is an estimate, and the two cache estimates can overlap. These limits cover caches. Temporary surfaces, active textures, and driver allocations can require additional memory.

The compositor reuses an appropriately sized render target and caches textures by immutable rendered pixels. Moving a layer, changing opacity, and changing blend mode can reuse a texture when the rendered pixels are unchanged. CPU effects can produce new pixel buffers and still need uploads. Closing a document releases textures unique to that document. Closing the last document releases the GPU context. Low available-memory reports trigger a trim, and a failed GPU context falls back to CPU with a cooldown before retrying.

The desktop benchmark uses the selected budgets, exercises transform, opacity, and blend edits, and releases each fixture's GPU resources after the run. Its results include cache and render-target counters, adapter and budget information, and a **Copy contents** button.

### GPU pointwise effects

On eligible 8-bit RGB OpenGL previews, Color Overlay, Brightness/Contrast, Hue/Saturation, Grayscale and opacity can run as a fused layer-local Skia shader. The shader uses the existing source texture, rounds each operation to its 8-bit boundary, and composites the result without a layer-level readback. Rendered chains share the document-owned texture cache. Changes to translation, layer opacity or blend mode can reuse the result. Changes to an effect rerun the fused pass with new uniforms. An unchanged CPU prefix can be reused for stacks whose last effects are supported.

The initial pointwise implementation used CPU fallback for complex effects, masks and transforms. Current shared-surface presentation and dirty rendering coverage are listed below. The benchmark includes a no-effects baseline, both priority effects in isolation, and a chained case, along with render median, p95 and maximum.

### Phase 3 stabilization and Phase 4 Gradient Overlay

GPU texture ownership now follows each raster layer's pixel revision. Replacing the pixels releases the superseded source and derived images when no other layer or document owns them. Deleted layers release their entries on the next eligible GPU render. Undo and redo retain the original document buffers and can rebuild evicted GPU resources. The bounded effect-variant lookup also releases results that it can no longer find.

The isolated benchmark cases used to clone the background Fill layer on every sample. This invalidated a cache keyed by the layer object and caused a full-canvas raster and GPU upload. The benchmark now keeps unchanged layers and the fill cache keys immutable color and dimensions. First-time texture uploads and effect shader setup can still affect isolated results. The desktop benchmark provides independent runs, warm-up iterations, and larger sample batches. It records cache settings and runtime shader initialization. A fresh compositor starts each independent run, while compiled runtime effects can stay initialized across runs. The sample multiplier repeats the original parameter sequence. Warm-ups are excluded from scenario timing and included in pipeline counters.

The first CPU clipping render following GPU rendering may evaluate CPU effects for the first time. It does not read back layer results or invalidate the GPU cache. Repeated clipping renders can reuse CPU effect results. The historical CPU clipping route uses full-region buffers, and its inclusive timing is reported separately.

Skia's resource-cache usage is an allocator-reported cache figure. PhotoChop's image bytes are a logical estimate, and shared or externally accounted resources make the two figures unsuitable for summation. Automatic limits retain their existing upper bounds and scale down further on low available-memory reports. Active render targets and driver allocations can exceed the reported cache budgets.

Phase 4 starts with RGB Gradient Overlay up to eight stops. It preserves stop alpha, interpolation, direction, blend, and layer coverage in the existing fused shader. Larger gradients and profiled color use the CPU path.

Pattern Overlay now runs in the same GPU chain for eligible Checker, Weave, Grain, and PNG tiles. The bitmap tile uses nearest-neighbor repeat sampling and the existing document-owned texture cache. CPU and GPU share decoded immutable PNG tiles. Scale and opacity are uniforms; a parameter change can reuse both image textures. Scales that cannot be represented exactly by the shader, profiled compositions, and other ineligible cases use the CPU. The rendering benchmark includes isolated procedural and bitmap Pattern Overlay cases.

### Phase 4 benchmark and implementation audit

The desktop benchmark keeps the historical scenarios and adds initial application, parameter edits, warm replay, and source-pixel edits for Pattern Overlay, Drop Shadow, Inner Shadow, Outer Glow, Inner Glow, Stroke, Bevel and Emboss, Bevel Contours, Bevel Textures, Gaussian Blur, and a stacked style case. Parameter edits sweep radii or pattern scales. The default is three independent runs with twice the normal steady-state samples. Initial application bypasses warm-ups. This case measures a cold effect result on an already used compositor, while the historical Cold Render also includes compositor startup.

The report distinguishes CPU and GPU effect evaluations from the compositor backend and includes observed fallback reasons. Warm replay can show no evaluations because the renderer reused an existing result. The first GPU-composited measured sample per case is compared with a CPU render outside the measured interval. It reports maximum alpha and premultiplied color differences in 8-bit levels. A GPU-composited image can contain styles evaluated on the CPU. Run `dotnet run --project CHOP.CLI -c Release -- benchmark-render --phase4` for three headless CPU baseline runs at 512 × 384.


### GPU Stroke, hard Drop Shadow, and benchmark profiles

Eligible 8-bit RGB previews render strokes using two separable GPU alpha-coverage passes. The same morphology primitive supports dilation and erosion with zero coverage outside the source. The resulting stroke stays in the existing texture cache. Supported gradient strokes and inside or centered blend modes share the same coverage pipeline. Coverage radii over 32 pixels and documents outside GPU eligibility use the CPU implementation. Isolated Drop Shadow with 100% spread and a radius of up to 32 pixels reuses the same GPU dilation. Its shader preserves the existing contour curves and the shadow offset. Softened shadows with unsupported settings retain CPU fallback.

In **Help → Run Rendering Benchmark**, **Quick** checks a few baseline cases at one size, **Targeted** exercises isolated and stacked layer styles, clipping, consecutive pixel and mask revisions, and shared viewport attachment, and **Full** runs the historical and Phase 4 suites at all sizes. The CLI supports `benchmark-render --quick`, `--targeted`, and `--full`. Reserve Full for milestones.

### Independent GPU effect switches

**Edit → Preferences → Performance → GPU Effects** controls each available GPU effect separately, including Inner Glow and Outer Glow. Turning off an effect keeps that operation on the CPU even when the document compositor is on the GPU. Benchmark reports record the same effect preferences used by the renderer. To compare documents side by side, open two saved copies of the project in separate panes and choose **View → Use CPU preview for this document** in one pane. These switches affect previews, and the existing CPU export and headless rendering paths remain in use.

The shared two-pass blur now reproduces the raster renderer's quantized, three-box approximation for effective sigma 2–16. The GPU effect path supports isolated Gaussian Blur, linear-contour softened Drop Shadow, Inner Shadow, Inner Glow, and Normal-blend Outer Glow with a linear contour and default range. Unsupported kernels, profile-sensitive styles, and unsupported glow parameters fall back. The Targeted benchmark includes shadow and glow cases so effect toggles and fallback are visible alongside the compositor backend.

**Edit → Preferences → Performance → GPU Alternatives** independently opts Gaussian Blur, Drop Shadow, Inner Shadow, Inner Glow, and Outer Glow into additional GPU paths. These include Skia's hardware blur outside the raster-matched kernel range, softened shadows with nonlinear contours, and broader Outer Glow range and contour settings. An effect's main GPU switch still takes precedence. The Targeted benchmark reports approximate evaluations separately, with a CPU reference for the first GPU-composited sample. GPU compositing and these alternatives are enabled by default. PhotoChop keeps saved GPU and effect preferences, including disabled options. Unsupported cases continue to use the CPU.

The Move tool aligns rendered layer bounds, including effects, to the selection bounds or the canvas. The six alignment options are available to scripts as `layer.align`.

**Replicator** repeats layer content along one axis (Linear), across both axes (Grid), or in a circle (Radial). Radial uses a spoke count, a distance from the center in pixels, and a rotary angle that points toward the center. The original stays at the first spoke. Random scatters copies within a set spread using a repeatable seed. Fractal places three smaller copies around each copy at each level, with configurable branch distance and scale.

**AutoMatrix** is docked on the right and available from the Window menu. Select **Add Property Control** to map a source property or an audio signal to a target range. AutoMatrix supports layer geometry, opacity, transforms, puppet joints, visualizer settings, and numeric parameters on supported effects. Audio sources expose bass, mids, treble, and volume. Links are evaluated on rendered timeline frames and animated exports, and can feed other links. Script links with `automatrix.set`.

Audio visualizers also include a frequency line and a waveform with hard or Bézier interpolation, plus a resizable radial vignette. The vignette starts at canvas size and maps bass to the edge and treble inward, with a reverse direction option, gradient stops, and adjustable coverage.

**Audio Mix** is available in audio layer properties and on each timeline audio track. Adjust volume, stereo pan, and bass, mid, and treble EQ. Track volume multiplies the layer volume, and track pan and EQ add to the layer settings. Mute and Solo are available on track headers. EQ playback requires FFmpeg. Use `audio.mix` with `mix` and an optional zero-based `track` for scripting.

AutoMatrix exposes the four Fill color channels separately on a normalized 0–1 scale. A link's **Factor** multiplies the mapped distance from Target min. A factor of 1 keeps the full range, and 0 holds Target min.

New Document remembers whether to create the starter layer and group. In Free Transform, right-click anywhere in the viewport to set the rotation pivot, including outside the transform box. Right-click the pivot to reset it.

AutoMatrix offers edge and midpoint anchors for Transform Scale X and Y. Transform edits the artwork in layer-local space. Canvas Placement positions and scales that transformed result, including document-wide canvas and image resizing. Resizing updates placement consistently across keyframes.

New Document can add a white Fill layer below the starter artwork and remembers both checkboxes. Timeline **Apply** sets keyframe count, FPS, and duration together, using frames, seconds, or minutes. The keys are spread across the resulting frame range. **Pause** keeps the current frame while **Stop** rewinds. Commit a custom Free Transform pivot with Apply or Enter to save it on the layer for later transforms and AutoMatrix rotation.
