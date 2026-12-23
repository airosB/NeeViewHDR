> [!NOTE]
> NeeViewHDR is an unofficial fork of [NeeView](https://github.com/neelabo/NeeView) designed to display HDR images, including those with Gain Maps.
> It is not affiliated with or endorsed by the original author.
> **Please do not report NeeViewHDR problems to the NeeView project.**
>
> - Added a new GPU rendering path specifically for HDR images
> - Left the existing SDR rendering path mostly untouched
> - Added a command to toggle HDR ON/OFF, which can be assigned to a keyboard shortcut
>
> I also threw in a few extra features I personally wanted:
> - An undo feature for images deleted within NeeView (a rough implementation that simply mimics pressing Ctrl+Z in File Explorer)
> - Registered the above feature as an assignable command
> - Faster app startup times
> - Pressing the Delete key repeatedly no longer skips deletions (NeeView loses key presses while the Windows progress window is in front, so NeeViewHDR hides that window when deleting a single file)
>
> **Download:** [NeeViewHDR Releases](https://github.com/airosB/NeeViewHDR/releases)
>
> **Version numbers:** NeeViewHDR keeps the version number of the NeeView release it is based on, and adds its own revision number after it.
> For example, `46.3-hdr.1` is the first NeeViewHDR release based on NeeView 46.3.
>
> **Build:** See [BUILD.md](BUILD.md) for the prerequisites and how to build the release package.
>
> **License:** NeeView is created by Ito Mitsuhiro (nee) and released under the MIT License. NeeViewHDR is distributed under the same license. See [LICENSE.md](LICENSE.md).
>
> Everything below this note is the original NeeView README.


# <img src="docs/assets/images/AppIcon.png" align="absmiddle"/>  NeeView

**[NeeView Portal Site (English/日本語)](https://neelabo.github.io/NeeView)**

> [!WARNING]
> The only official NeeView website is `neelabo.github.io/NeeView`.  
> Any other sites featuring NeeView as their main content may be imposters and are dangerous.

### Screenshot
![Screenshot](docs/assets/images/NeeView42.en-us.jpg)

## Notice

> [!IMPORTANT]
> Installer version: The installation type has been changed to Per-User.

Starting with v45.0, the installation type changes to Per-User, eliminating the need for administrator privileges.
Per-Machine installations from v44.1 or earlier cannot coexist and must be uninstalled first. If the new installer detects a v44.1 or earlier installation, it will display a dialog prompting uninstallation and halt the installation process. User data will be carried over.

## Description

An image viewer that allows you to browse images in folders and compressed files like a book.
Powerful customization is available.

- Supported image format (bmp, jpg, gif, tiff, png, webp, ico, WIC images)
- Compressed file support (zip, rar, 7z, lzh, cbr, cbz, cb7, ...)
- Recursive compressed file support
- PDF support
- Video play support
- Touch operation supported
- Mouse gesture supported
- Key customization, gesture setting
- Movement, rotation, scaling by dragging
- Loupe mode
- Facing mode
- Full screen mode
- Slide show
- Susie plugin support
- Image drop from web browser
- Command extension by scripts

### System Requirements

* Windows 10 64bit or higher

## Download

- [GitHub Releases](https://github.com/neelabo/NeeView/releases)
- [Microsoft Store](https://www.microsoft.com/store/apps/9p24z53hc1jr)
- [Vector](https://www.vector.co.jp/soft/winnt/art/se512262.html)

## Development Environment

* VisualStudio 2026
    -  .NET Desktop Development
    - Desktop development in C++

## Development of Language Files

- [Development of Language Files](NeeView/Languages)

## Branching Strategy

### master

This is the main development branch. Basically, pull requests are accepted here.

### version-XX

Branches of each major version.
When development of the next major version begins on the master branch, a branch is created to maintain the current major version.

### feature-XX

Branches for feature development.
It will be removed when merged into the master branch.
These branches are working branches and are not guaranteed in any way.

## Versioning Strategy

> MAJOR  . MINOR . BUILD

Update the MAJOR version with any feature additions or changes.

If there are no changes in functionality, such as bug fixes, the MINOR version will be updated.

The BUILD version is automatically assigned the number of commits up to that revision. It is internal and not public.
