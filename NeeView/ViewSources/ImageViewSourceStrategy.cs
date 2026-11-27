using NeeView.ComponentModel;
using NeeView.Media.Imaging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace NeeView
{
    public class ImageViewSourceStrategy : IViewSourceStrategy
    {
        private readonly Picture _picture;
        private bool? _lastHdrRequested;
        private bool? _lastAdvancedColorEnabled;


        public ImageViewSourceStrategy(IPictureSource pictureSource)
        {
            _picture = new Picture(pictureSource);
        }


        /// <summary>
        /// 要求サイズで生成されているかチェック
        /// </summary>
        public bool CheckLoaded(Size size)
        {
            if (!_picture.IsCreated(size))
            {
                return false;
            }

            var hdrRequested = Config.Current.Image.Standard.IsHdrDisplayEnabled;
            var advancedColorEnabled = HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled;
            if (_lastHdrRequested != hdrRequested || _lastAdvancedColorEnabled != advancedColorEnabled)
            {
                return false;
            }

            return true;
        }


        public async Task<DataSource> LoadCoreAsync(PageDataSource data, Size size, CancellationToken token)
        {
            // NOTE: 非同期で処理されることを期待している
            NVDebug.AssertMTA();

            var pictureInfo = data.PictureInfo;

            if (data is not null && pictureInfo is not null)
            {
                var rawData = (data.Data as IHasRawData)?.RawData;
                if (rawData is null) throw new InvalidOperationException($"No elements required for image generation");
                var isCreated = await _picture.CreateImageSourceAsync(rawData, size, token);

#if DEBUG
                if (pictureInfo is not null && _picture.ImageSource is not null)
                {
                    var requestSize = size;
                    var sourceSize = pictureInfo.Size;
                    var pictureSize = new Size(_picture.ImageSource.GetPixelWidth(), _picture.ImageSource.GetPixelHeight());
                    //Debug.WriteLine($"CreateBitmapImage: {_pageContent.ArchiveEntry}: {sourceSize:f0}: {requestSize:f0} -> {pictureSize:f0}");
                }
#endif

                if (_picture.ImageSource is null)
                {
                    // Race-safe path: request/context can change while async image creation is running.
                    // Returning empty data lets the loader retry on the next update without process termination.
                    Trace.WriteLine($"HDRDBG: ImageViewSourceStrategy image is null after CreateImageSourceAsync. created={isCreated}, size={size}");
                    _lastHdrRequested = null;
                    _lastAdvancedColorEnabled = null;
                    return new DataSource(null, 0, null);
                }

                _lastHdrRequested = Config.Current.Image.Standard.IsHdrDisplayEnabled;
                _lastAdvancedColorEnabled = HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled;
                return new DataSource(new ImageViewData(_picture.ImageSource), _picture.GetMemorySize(), null);
            }
            else
            {
                return new DataSource(null, 0, null);
            }
        }

        public void Unload()
        {
            _picture.ClearImageSource();
            _lastHdrRequested = null;
            _lastAdvancedColorEnabled = null;
        }
    }
}
