using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ScreenTranslator.Capture;
using ScreenTranslator.Configuration;
using ScreenTranslator.Ocr;
using ScreenTranslator.Translation;
using ScreenTranslator.Translation.Exceptions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ScreenTranslator.Workflow;

internal sealed class ScreenTranslationWorkflow(
    IScreenCaptureService captureService,
    IMonitorService monitorService,
    IOcrService ocrService,
    ITranslationService translatorService,
    IOptions<ResultWindowOptions> resultOptions,
    ILastSelectionStore lastSelection,
    ILogger<ScreenTranslationWorkflow> logger,
    IOptions<TranslationOptions> translationOptions,
    IOptions<HotkeyOptions> hotkeyOptions) : IScreenTranslationWorkflow
{
    private readonly ResultWindowOptions _resultOptions = resultOptions.Value;
    private readonly TranslationOptions _translationOptions = translationOptions.Value;
    private readonly HotkeyOptions _hotkeyOptions = hotkeyOptions.Value;
    private int _isBusy;

    public async Task RepeatLastAsync()
    {
        if (Interlocked.CompareExchange(ref _isBusy, 1, 0) != 0)
        {
            logger.LogDebug("Repeat-last ignored: pipeline already busy");
            return;
        }

        logger.LogDebug("Repeat-last hotkey pressed");

        try
        {
            if (lastSelection.Last is not { } region)
            {
                logger.LogInformation("Repeat-last pressed but no previous selection");
                var monitor = monitorService.GetMonitorUnderCursor();
                ResultWindow.ShowImmediate($"Спочатку виділи область ({_hotkeyOptions.Select})", _resultOptions, selectionScreenRect: null, monitor.Bounds);
                return;
            }

            var (selectionScreenRect, monitorBounds) = region;

            var frame = captureService.CaptureRegion(monitorBounds);

            var localRect = new Int32Rect(
                selectionScreenRect.X - monitorBounds.X,
                selectionScreenRect.Y - monitorBounds.Y,
                selectionScreenRect.Width,
                selectionScreenRect.Height);

            if (localRect.X < 0 || localRect.Y < 0 ||
                localRect.X + localRect.Width > frame.Image.PixelWidth ||
                localRect.Y + localRect.Height > frame.Image.PixelHeight)
            {
                logger.LogInformation("Repeat-last selection {Rect} outside current frame {W}x{H}", localRect, frame.Image.PixelWidth, frame.Image.PixelHeight);
                ResultWindow.ShowImmediate($"Виділення за межами екрана — перевиділи область ({_hotkeyOptions.Select})", _resultOptions, selectionScreenRect: null, monitorBounds);
                return;
            }

            var cropped = new CroppedBitmap(frame.Image, localRect);

            await ProcessRegionAsync(cropped, selectionScreenRect, monitorBounds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Repeat-last pipeline failed");
            TryShowCenteredError();
        }
        finally
        {
            Interlocked.Exchange(ref _isBusy, 0);
        }
    }

    public async Task SelectAndTranslateAsync()
    {
        if (Interlocked.CompareExchange(ref _isBusy, 1, 0) != 0)
        {
            logger.LogDebug("Select ignored: pipeline already busy");
            return;
        }

        logger.LogDebug("Select hotkey pressed");

        try
        {
            var monitor = monitorService.GetMonitorUnderCursor();
            var frame = captureService.CaptureRegion(monitor.Bounds);

            var region = await ShowSelectionAsync(frame.Image, monitor.Bounds);
            if (region is null)
            {
                logger.LogDebug("Selection cancelled");
                return;
            }

            var cropped = new CroppedBitmap(frame.Image, region.Value);
            var selectionScreenRect = new Int32Rect(
                monitor.Bounds.X + region.Value.X,
                monitor.Bounds.Y + region.Value.Y,
                region.Value.Width,
                region.Value.Height);
            lastSelection.Last = new SelectionRegion(selectionScreenRect, monitor.Bounds);

            await ProcessRegionAsync(cropped, selectionScreenRect, monitor.Bounds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Select pipeline failed");
            TryShowCenteredError();
        }
        finally
        {
            Interlocked.Exchange(ref _isBusy, 0);
        }
    }

    private static async Task<Int32Rect?> ShowSelectionAsync(BitmapSource frame, Int32Rect monitorBounds)
    {
        var previousForeground = Capture.NativeMethods.GetForegroundWindow();

        try
        {
            var selectionWindow = new SelectionWindow(frame, monitorBounds);
            selectionWindow.Show();
            return await selectionWindow.Result;
        }
        finally
        {
            if (previousForeground != IntPtr.Zero)
                Capture.NativeMethods.SetForegroundWindow(previousForeground);
        }
    }

    private async Task ProcessRegionAsync(
        BitmapSource cropped,
        Int32Rect selectionScreenRect,
        Int32Rect monitorBounds)
    {
        var text = await ocrService.RecognizeAsync(cropped);
        if (string.IsNullOrWhiteSpace(text))
        {
            logger.LogInformation("OCR returned empty text for region {Rect}", selectionScreenRect);
            ResultWindow.ShowImmediate("Текст не розпізнано", _resultOptions, selectionScreenRect, monitorBounds);
            return;
        }

        var window = ResultWindow.ShowLoading(_resultOptions, selectionScreenRect, monitorBounds);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(_translationOptions.TimeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, window.ClosedToken);

        try
        {
            var translated = await translatorService.TranslateAsync(text, linkedCts.Token);
            window.SetTranslation(text, translated);
        }
        catch (OperationCanceledException) when (window.ClosedToken.IsCancellationRequested)
        {
            logger.LogDebug("Translation cancelled by user closing the window");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Translation timed out after {Seconds}s", _translationOptions.TimeoutSeconds);
            window.SetError(text, "Таймаут — перевір мережу");
        }
        catch (TranslationException ex)
        {
            logger.LogWarning(ex, "Translation failed: {Kind}", ex.Kind);
            window.SetError(text, FormatTranslationError(ex.Kind));
        }
    }

    private void TryShowCenteredError()
    {
        try
        {
            var monitor = monitorService.GetMonitorUnderCursor();
            ResultWindow.ShowImmediate("Сталася помилка. Деталі — у логах.", _resultOptions, selectionScreenRect: null, monitor.Bounds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to show error UI after pipeline failure");
        }
    }

    private static string FormatTranslationError(TranslationErrorKind kind) => kind switch
    {
        TranslationErrorKind.Authorization  => "Невалідний ключ DeepL",
        TranslationErrorKind.Quota          => "Ліміт DeepL вичерпано на цей місяць",
        TranslationErrorKind.Connection     => "Немає з'єднання",
        _                                   => "Помилка перекладу"
    };
}
