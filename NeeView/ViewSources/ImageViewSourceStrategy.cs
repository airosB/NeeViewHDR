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
        private readonly IPictureSource _pictureSource;
        private bool? _lastHdrRequested;

        /// <summary>
        /// このページ。HDR 表示のテクスチャの先読みで、表示中のページからの距離を決めるのに使う。ブックのページでないとき（サムネイルなど）は null。
        /// </summary>
        public PageContent? PageContent { get; set; }


        public ImageViewSourceStrategy(IPictureSource pictureSource)
        {
            _picture = new Picture(pictureSource);
            _pictureSource = pictureSource;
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
            if (_lastHdrRequested != hdrRequested)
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
                    return new DataSource(null, 0, null);
                }

                _lastHdrRequested = Config.Current.Image.Standard.IsHdrDisplayEnabled;

                // HDR 表示用の子ウィンドウで描くテクスチャを、デコードが終わったこの時点で作り始める（先読み）。
                if (_picture.ImageSource is System.Windows.Media.Imaging.BitmapSource bitmap)
                {
                    var entry = _pictureSource.ArchiveEntry;
                    var payloadKey = UltraHdrPayloadStore.CreateKey(entry.EntryFullName, bitmap.PixelWidth, bitmap.PixelHeight);
                    HdrViewPresenter.RequestPrefetch(bitmap, payloadKey, entry.EntryLastName, PageContent);
                }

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
        }
    }
}
