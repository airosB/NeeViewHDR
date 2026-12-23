using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace NeeView.IO
{
    /// <summary>
    /// IFileOperation wrapper
    /// </summary>
    public static class FileOperation
    {
        /// <summary>
        /// Moves the specified files or folders to the destination folder.
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="sourcePaths"></param>
        /// <param name="destFolderPath"></param>
        /// <returns>Execution results</returns>
        public static FolderOperatonResult MoveToFolder(IntPtr owner, IEnumerable<string> sourcePaths, string destFolderPath)
        {
            var fileOp = CreateFileOperation(owner);

            var sink = new MoveItemsSink();
            fileOp.Advise(sink, out uint cookie);

            try
            {
                var destFolder = CreateShellItem(destFolderPath);

                foreach (var item in sourcePaths.Select(e => CreateShellItem(e)))
                {
                    fileOp.MoveItem(item, destFolder, null, null);
                }

                fileOp.PerformOperations();

                return new FolderOperatonResult(sink.Results);
            }
            catch (Exception ex) when (IsUserCancellation(ex))
            {
                return new FolderOperatonResult();
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
        }

        /// <summary>
        /// Moves the specified file or folder to the secified path.
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="sourcePath"></param>
        /// <param name="destPath"></param>
        /// <returns></returns>
        public static FolderOperatonResult Move(IntPtr owner, string sourcePath, string destPath)
        {
            var destSplitPath = SplitPath(destPath);

            var fileOp = CreateFileOperation(owner);

            var sink = new MoveItemsSink();
            fileOp.Advise(sink, out uint cookie);

            try
            {
                var destFolder = CreateShellItem(destSplitPath.Directory);
                var item = CreateShellItem(sourcePath);

                fileOp.MoveItem(item, destFolder, destSplitPath.FileName, null);

                fileOp.PerformOperations();

                return new FolderOperatonResult(sink.Results);
            }
            catch (Exception ex) when (IsUserCancellation(ex))
            {
                return new FolderOperatonResult();
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
        }

        /// <summary>
        /// Copy the specified files or folders to the destination folder.
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="sourcePaths"></param>
        /// <param name="destFolderPath"></param>
        /// <returns>Execution results</returns>
        public static FolderOperatonResult CopyToFolder(IntPtr owner, IEnumerable<string> sourcePaths, string destFolderPath)
        {
            var fileOp = CreateFileOperation(owner);

            var sink = new CopyItemsSink();
            fileOp.Advise(sink, out uint cookie);

            try
            {
                var destFolder = CreateShellItem(destFolderPath);

                foreach (var item in sourcePaths.Select(e => CreateShellItem(e)))
                {
                    fileOp.CopyItem(item, destFolder, null, null);
                }

                fileOp.PerformOperations();

                return new FolderOperatonResult(sink.Results);
            }
            catch (Exception ex) when (IsUserCancellation(ex))
            {
                return new FolderOperatonResult();
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
        }

        /// <summary>
        /// Copy the specified file or folder to the secified path.
        /// 
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="sourcePath"></param>
        /// <param name="destPath"></param>
        /// <returns></returns>
        public static FolderOperatonResult Copy(IntPtr owner, string sourcePath, string destPath)
        {
            var destSplitPath = SplitPath(destPath);

            var fileOp = CreateFileOperation(owner);

            var sink = new CopyItemsSink();
            fileOp.Advise(sink, out uint cookie);

            try
            {
                var destFolder = CreateShellItem(destSplitPath.Directory);
                var item = CreateShellItem(sourcePath);

                fileOp.CopyItem(item, destFolder, destSplitPath.FileName, null);

                fileOp.PerformOperations();

                return new FolderOperatonResult(sink.Results);
            }
            catch (Exception ex) when (IsUserCancellation(ex))
            {
                return new FolderOperatonResult();
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
        }

        /// <summary>
        /// Delete the specified files.
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="sourcePaths"></param>
        /// <param name="wantNukeWarning">Warn when files cannot be moved to the recycle bin</param>
        /// <param name="showProgress">Show the progress window. The window takes the keyboard focus while it is open</param>
        /// <returns>Execution results</returns>
        public static FolderOperatonResult Delete(IntPtr owner, IEnumerable<string> sourcePaths, bool wantNukeWarning, bool showProgress)
        {
            var fileOp = CreateFileOperation(owner);

            var flags = FILEOPERATION_FLAGS.FOF_ALLOWUNDO | FILEOPERATION_FLAGS.FOF_NOCONFIRMATION;
            if (wantNukeWarning)
            {
                flags |= FILEOPERATION_FLAGS.FOF_WANTNUKEWARNING;
            }
            if (!showProgress)
            {
                flags |= FILEOPERATION_FLAGS.FOF_SILENT;
            }

            fileOp.SetOperationFlags(flags);

            var sink = new DeleteItemsSink();
            fileOp.Advise(sink, out uint cookie);

            try
            {
                foreach (var item in sourcePaths.Select(e => CreateShellItem(e)))
                {
                    fileOp.DeleteItem(item, null);
                }

                fileOp.PerformOperations();

                return new FolderOperatonResult(sink.Results);
            }
            catch (Exception ex) when (IsUserCancellation(ex))
            {
                return new FolderOperatonResult();
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
        }

        /// <summary>
        /// Explorer の「元に戻す」(Ctrl+Z) を実行する。
        /// </summary>
        /// <remarks>
        /// Shell.Application にはファイル操作の undo を呼ぶメソッドが無いため、
        /// Explorer のフォルダービュー (SHELLDLL_DefView) に「元に戻す」メニューのコマンドを送る。
        /// 戻るのは Explorer の undo 履歴の先頭なので、削除以外の操作が戻ることもある。
        /// </remarks>
        /// <returns>コマンドの送り先が見つかったときは true</returns>
        public static bool UndoDelete()
        {
            var defView = FindShellDefView();
            if (defView == IntPtr.Zero) return false;
            return PostMessageW(defView, WM_COMMAND, (IntPtr)FCIDM_SHVIEW_UNDO, IntPtr.Zero);
        }

        private const uint WM_COMMAND = 0x0111;
        private const int FCIDM_SHVIEW_UNDO = 0x701B;

        /// <summary>
        /// コマンドの送り先になる SHELLDLL_DefView を探す。
        /// デスクトップのビューを優先し、無いときは開いている Explorer ウィンドウのビューを使う。
        /// </summary>
        private static IntPtr FindShellDefView()
        {
            // 通常、デスクトップのビューは Progman の子になる
            var progman = FindWindowW("Progman", null);
            if (progman != IntPtr.Zero)
            {
                var view = FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (view != IntPtr.Zero) return view;
            }

            // 壁紙のスライドショーなどを使っていると、デスクトップのビューは WorkerW の子に移る
            var workerW = IntPtr.Zero;
            while ((workerW = FindWindowExW(IntPtr.Zero, workerW, "WorkerW", null)) != IntPtr.Zero)
            {
                var view = FindWindowExW(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (view != IntPtr.Zero) return view;
            }

            // デスクトップが見つからないときは、開いている Explorer ウィンドウのビューを探す
            var cabinet = IntPtr.Zero;
            while ((cabinet = FindWindowExW(IntPtr.Zero, cabinet, "CabinetWClass", null)) != IntPtr.Zero)
            {
                var view = FindDescendantWindow(cabinet, "SHELLDLL_DefView");
                if (view != IntPtr.Zero) return view;
            }

            return IntPtr.Zero;
        }

        private static IntPtr FindDescendantWindow(IntPtr parent, string className)
        {
            var child = IntPtr.Zero;
            while ((child = FindWindowExW(parent, child, null, null)) != IntPtr.Zero)
            {
                var buffer = new char[256];
                var length = GetClassNameW(child, buffer, buffer.Length);
                if (length > 0 && new string(buffer, 0, length) == className) return child;

                var found = FindDescendantWindow(child, className);
                if (found != IntPtr.Zero) return found;
            }
            return IntPtr.Zero;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// Check user cancellation exception
        /// </summary>
        /// <param name="ex"></param>
        /// <returns></returns>
        private static bool IsUserCancellation(Exception ex)
        {
            if (ex is OperationCanceledException) return true;

            if (ex is not COMException comException) return false;

            uint hResult = (uint)comException.HResult;

            return hResult == 0x80270000 // COPYENGINE_E_USER_CANCELLED (IFileOperation)
                || hResult == 0x800704C7; // ERROR_CANCELLED (Win32)
        }


        /// <summary>
        /// Split the path into directory and filename
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        /// <exception cref="IOException"></exception>
        private static (string Directory, string FileName) SplitPath(string path)
        {
            var directory = System.IO.Path.GetDirectoryName(path) ?? throw new IOException($"Illegal path: {path}");
            var filename = System.IO.Path.GetFileName(path) ?? throw new IOException($"Illegal path: {path}");
            return (directory, filename);
        }

        /// <summary>
        /// Create IFileOperation instance
        /// </summary>
        /// <param name="owner"></param>
        /// <returns></returns>
        private static IFileOperation CreateFileOperation(IntPtr hwnd)
        {
            PInvoke.CoCreateInstance(typeof(global::Windows.Win32.UI.Shell.FileOperation).GUID, null, CLSCTX.CLSCTX_ALL, out IFileOperation fileOp).ThrowOnFailure();

            if (hwnd != IntPtr.Zero)
            {
                fileOp.SetOwnerWindow(new global::Windows.Win32.Foundation.HWND(hwnd));
            }

            return fileOp;
        }

        /// <summary>
        /// Create an IShellItem from a path
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        private static IShellItem CreateShellItem(string path, bool isDirectory = false)
        {
            try
            {
                PInvoke.SHCreateItemFromParsingName(path, null, typeof(IShellItem).GUID, out var itemPtr).ThrowOnFailure();
                if (itemPtr is null)
                {
                    throw new COMException("Failed to create shell item");
                }
                return (IShellItem)itemPtr;
            }
            catch (Exception ex)
            {
                throw new COMException($"{ex.Message} '{path}'", ex);
            }
        }
    }
}

