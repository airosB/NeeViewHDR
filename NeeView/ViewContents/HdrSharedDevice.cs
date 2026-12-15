using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using static Vortice.Direct3D11.D3D11;

namespace NeeView
{
    /// <summary>
    /// HDR 表示で使う D3D11 のデバイス。表示用の子ウィンドウ（HdrViewPresenter）と、
    /// テクスチャを作る作業用のスレッドが同じデバイスを使う。
    /// 借りている数が 0 になっても、HDR 表示が有効なあいだは捨てずに持っておく（次に使うときにすぐ使えるように）。
    /// </summary>
    internal static class HdrSharedDevice
    {
        // _device、_context、_refCount、_isRetained は _lock の中で読み書きする。
        // _prewarmStarted は Interlocked で読み書きする。
        private static readonly object _lock = new();
        private static ID3D11Device? _device;
        private static ID3D11DeviceContext? _context;
        private static int _refCount;
        private static bool _isRetained;
        private static int _prewarmStarted;

        /// <summary>
        /// 共有のデバイスを借りる。無ければ作る。
        /// 借りているあいだは捨てられない。返すときは Release を呼ぶ。
        /// </summary>
        public static bool TryAcquire(out ID3D11Device? device, out ID3D11DeviceContext? context)
        {
            lock (_lock)
            {
                if (!TryEnsureDevice())
                {
                    device = null;
                    context = null;
                    return false;
                }

                _refCount++;
                device = _device;
                context = _context;
                return true;
            }
        }

        /// <summary>
        /// 借りていたデバイスを返す。借りている数が 0 になり、持ち続ける指定も無ければ捨てる。
        /// </summary>
        public static void Release()
        {
            lock (_lock)
            {
                _refCount = Math.Max(0, _refCount - 1);
                if (_refCount == 0 && !_isRetained)
                {
                    DisposeDevice();
                }
            }
        }

        /// <summary>
        /// HDR 表示で最初の画像を出す前に、共有のデバイスを別のスレッドで作っておく。
        /// 起動時の確認から引き継いだデバイスがあれば、それを使う。
        /// 1 回だけ動く（ReleaseRetainedIfUnused のあとは、また動く）。
        /// 作ったデバイスは、借りている数が 0 になっても、ReleaseRetainedIfUnused を呼ぶまで捨てずに持っておく。
        /// </summary>
        public static void Prewarm()
        {
            if (Interlocked.Exchange(ref _prewarmStarted, 1) != 0)
            {
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    var start = HdrPerfLog.Now;
                    lock (_lock)
                    {
                        _isRetained = true;
                        if (!TryEnsureDevice())
                        {
                            return;
                        }
                    }

                    HdrPerfLog.Write($"prewarm device={HdrPerfLog.Since(start):0.0}");
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"HDR: Prewarm failed. {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 起動時の確認（TrueHdrPresentationProbe）で作ったデバイスを、共有のデバイスとして引き継ぐ。
        /// 引き継いだら true を返す。そのときデバイスを捨てるのはこちらの役目になる。
        /// 起動が終わるまでは捨てずに持ち、HDR 表示を使うかどうかは ReleaseRetainedIfUnused で決める。
        /// </summary>
        public static bool TryAdopt(ID3D11Device device, ID3D11DeviceContext context)
        {
            lock (_lock)
            {
                if (_device is not null)
                {
                    return false;
                }

                _device = device;
                _context = context;
                _isRetained = true;
                Trace.WriteLine("HDR: Adopted the probe device as the shared device.");
                return true;
            }
        }

        /// <summary>
        /// HDR 表示を使わないときに呼ぶ。持ち続けていた共有のデバイスを、借りている人がいなければ捨てる。
        /// 借りている人がいれば、最後の 1 人が返したときに捨てる。
        /// </summary>
        public static void ReleaseRetainedIfUnused()
        {
            lock (_lock)
            {
                _isRetained = false;
                // また HDR 表示をオンにしたときに、もう一度準備できるようにする。
                Interlocked.Exchange(ref _prewarmStarted, 0);
                if (_refCount == 0 && _device is not null)
                {
                    DisposeDevice();
                    Trace.WriteLine("HDR: Released the retained shared device because HDR display is disabled.");
                }
            }
        }

        /// <summary>
        /// デバイスが使えなくなった（DXGI_ERROR_DEVICE_REMOVED など）ことを知らせる。
        /// それが今の共有のデバイスなら捨て、次に借りるときに新しいデバイスを作る。
        /// 借りている数は変えないので、借りていた人は今までどおり Release を呼ぶ。
        /// </summary>
        public static void ReportLost(ID3D11Device device)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_device, device))
                {
                    return;
                }

                DisposeDevice();
                Trace.WriteLine("HDR: Discarded the shared device because it was removed.");
            }
        }

        /// <summary>
        /// 共有のデバイスが無ければ作る。_lock の中で呼ぶ。
        /// </summary>
        private static bool TryEnsureDevice()
        {
            if (_device is not null && _context is not null)
            {
                return true;
            }

            var result = D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                Array.Empty<FeatureLevel>(),
                out ID3D11Device? device,
                out ID3D11DeviceContext? context);

            if (result.Failure || device is null || context is null)
            {
                device?.Dispose();
                context?.Dispose();
                Trace.WriteLine($"HDR: Shared device creation failed. result={result}");
                return false;
            }

            _device = device;
            _context = context;
            return true;
        }

        /// <summary>
        /// 共有のデバイスを捨てる。_lock の中で呼ぶ。
        /// </summary>
        private static void DisposeDevice()
        {
            _context?.Dispose();
            _context = null;
            _device?.Dispose();
            _device = null;
        }
    }
}
