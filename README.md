# QuickImageTool

A lightweight single-file image grabber, cropper, resizer, and basic drawing tool for Windows that compiles directly with csc.exe and starts maximized on launch.

<img width="1920" height="1200" alt="image" src="https://github.com/user-attachments/assets/f35b7688-5819-4ae6-b0ae-8f3cbbc37522" />


**Features**

Captures all connected screens automatically on startup.

Cropping and selection workflow: drag to select, left-click inside a selection to zoom into it, left-click outside to clear the selection, or right-click inside to crop.

Freehand drawing with adjustable brush size and color selection.

Resizing with locked aspect ratio (W and H boxes up to 50,000 px) plus a one-click 75% scale button.

Zoom slider, mouse-wheel zoom, fit-to-screen button, right-drag panning, and undo for both image edits and zoom/view changes (up to 10 steps).

File and clipboard support: open, save (PNG, JPG, BMP), copy, and paste images.

**Usage**

Compile with your .ico file (for example paint.ico or paint_small.ico):

**C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe /target:winexe /win32icon:paint.ico /out:QuickImageTool.exe QuickImageTool.cs
**

Run QuickImageTool.exe — it opens maximized with all monitors captured and ready to crop, annotate, resize, copy, or save.

Drag to select; left-click inside a selection to zoom into it, left-click outside to drop it, or right-click inside to crop; right-drag to pan.

**Hotkeys:**

Ctrl+O: Open image

Ctrl+S: Save image

Ctrl+C: Copy the image (from selected area)

Ctrl+V: Paste image from clipboard

Ctrl+Z: Undo view or edit

Ctrl+Y: Crop the selection

Ctrl+Enter: Take a new screenshot

C: Crop mode

D: Draw mode

S: Scale to 75%

F: Fit to screen

Enter: Apply custom resize (in W/H)

Esc: Close program
