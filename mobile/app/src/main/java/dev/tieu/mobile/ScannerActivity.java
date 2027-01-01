package dev.tieu.mobile;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.ImageFormat;
import android.graphics.Matrix;
import android.graphics.SurfaceTexture;
import android.hardware.camera2.CameraAccessException;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.params.OutputConfiguration;
import android.hardware.camera2.params.SessionConfiguration;
import android.media.ImageReader;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;
import android.util.Size;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.widget.FrameLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.Arrays;
import java.util.Comparator;

/** No camera frames are persisted. Only a validated TieU invitation leaves this private activity. */
public final class ScannerActivity extends Activity implements TextureView.SurfaceTextureListener {
  private TextureView preview;
  private TextView hint;
  private boolean active, opening;
  private int generation;
  private CameraDevice device;
  private Surface surface;
  private ImageReader frames;
  private HandlerThread worker;
  private Size resolution;
  private int orientation;

  @Override protected void onCreate(Bundle state) {
    super.onCreate(state);
    Ui ui = new Ui(this);
    var root = new ScrollView(this);
    root.setFillViewport(true);
    root.setBackgroundColor(ui.paper);
    var body = ui.box(false);
    body.setGravity(Gravity.CENTER);
    ui.pad(body, 24, 20);
    root.addView(body);
    body.addView(ui.label("扫描电脑配对码", 23, ui.ink, true));
    hint = ui.label("对准贴友桌面版中的二维码", 15, ui.dim, false);
    hint.setGravity(Gravity.CENTER);
    ui.put(body, hint, 10);
    FrameLayout camera = new FrameLayout(this) {
      @Override protected void onMeasure(int w, int h) {
        int s = MeasureSpec.makeMeasureSpec(Math.min(MeasureSpec.getSize(w), ui.dp(352)), MeasureSpec.EXACTLY);
        super.onMeasure(s, s);
      }
    };
    camera.setBackground(ui.shape(0xff10151d, 18, false));
    camera.setClipToOutline(true);
    preview = new TextureView(this);
    preview.setSurfaceTextureListener(this);
    camera.addView(preview);
    ui.put(body, camera, 24);
    var note = ui.label("仅在本机识别，不保存画面", 13, ui.dim, false);
    note.setGravity(Gravity.CENTER);
    ui.put(body, note, 16);
    ui.put(body, ui.action("改为手动输入", false, v -> {
      setResult(RESULT_FIRST_USER);
      finish();
    }), 24);
    ui.content(root);
  }

  @Override protected void onResume() {
    super.onResume();
    active = true;
    startPreview();
  }

  @Override protected void onPause() {
    active = false;
    release();
    super.onPause();
  }

  private void release() {
    generation++;
    if (device != null) device.close();
    if (surface != null) surface.release();
    if (worker != null) {
      // A decoded frame may still have a borrowed direct Y buffer on the worker.
      if (frames != null) {
        frames.setOnImageAvailableListener(null, null);
        new Handler(worker.getLooper()).post(frames::close);
      }
      worker.quitSafely();
    }
    worker = null;
    device = null;
    surface = null;
    frames = null;
    opening = false;
  }

  private void failed(int current) {
    if (current != generation) return;
    release();
    hint.setText("相机不可用，请返回重试或手动输入");
  }

  private void startPreview() {
    if (!active || opening || !preview.isAvailable()) return;
    opening = true;
    int current = ++generation;
    if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
      failed(current);
      return;
    }
    try {
      CameraManager manager = getSystemService(CameraManager.class);
      for (String id : manager.getCameraIdList()) {
        CameraCharacteristics config = manager.getCameraCharacteristics(id);
        if (!Integer.valueOf(CameraCharacteristics.LENS_FACING_BACK)
            .equals(config.get(CameraCharacteristics.LENS_FACING))) continue;
        var map = config.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
        if (map == null) continue;
        var displays = Arrays.asList(map.getOutputSizes(SurfaceTexture.class));
        resolution = Arrays.stream(map.getOutputSizes(ImageFormat.YUV_420_888))
            .filter(s -> s.getWidth() <= 1280 && s.getHeight() <= 960 && displays.contains(s))
            .max(Comparator.comparingInt(Size::getHeight)).orElse(null);
        if (resolution == null) continue;
        orientation = config.get(CameraCharacteristics.SENSOR_ORIENTATION);
        transform();
        manager.openCamera(id, getMainExecutor(), new CameraDevice.StateCallback() {
          @Override public void onOpened(CameraDevice opened) {
            if (current == generation) configure(opened, current);
            else opened.close();
          }
          @Override public void onDisconnected(CameraDevice camera) {
            camera.close();
            failed(current);
          }
          @Override public void onError(CameraDevice camera, int error) { onDisconnected(camera); }
        });
        return;
      }
    } catch (CameraAccessException | RuntimeException ignored) {
      // A blocked, absent, or currently occupied camera is not a blocker for pairing.
    }
    failed(current);
  }

  private void transform() {
    if (resolution == null || preview.getDisplay() == null) return;
    int rotation = preview.getDisplay().getRotation() * 90;
    float ratio = (float) resolution.getWidth() / resolution.getHeight();
    if (orientation % 180 != 0) ratio = 1 / ratio;
    float center = preview.getWidth() / 2f;
    Matrix matrix = new Matrix();
    matrix.setScale(Math.max(1f, ratio), Math.max(1f, 1 / ratio), center, center);
    matrix.postRotate(-rotation, center, center);
    preview.setTransform(matrix);
  }

  private void configure(CameraDevice opened, int current) {
    device = opened;
    try {
      var texture = preview.getSurfaceTexture();
      int w = resolution.getWidth(), h = resolution.getHeight();
      texture.setDefaultBufferSize(w, h);
      surface = new Surface(texture);
      worker = new HandlerThread("TieU-QR");
      worker.start();
      frames = ImageReader.newInstance(w, h, ImageFormat.YUV_420_888, 2);
      frames.setOnImageAvailableListener(new Reader(current), new Handler(worker.getLooper()));
      var builder = device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
      builder.addTarget(surface);
      builder.addTarget(frames.getSurface());
      var targets = Arrays.asList(new OutputConfiguration(surface), new OutputConfiguration(frames.getSurface()));
      device.createCaptureSession(new SessionConfiguration(SessionConfiguration.SESSION_REGULAR, targets,
          getMainExecutor(), new CameraCaptureSession.StateCallback() {
        @Override public void onConfigured(CameraCaptureSession session) {
          if (generation != current) return;
          try { session.setRepeatingRequest(builder.build(), null, null); }
          catch (CameraAccessException | RuntimeException ignored) { failed(current); }
        }
        @Override public void onConfigureFailed(CameraCaptureSession session) { failed(current); }
      }));
    } catch (CameraAccessException | RuntimeException ignored) {
      failed(current);
    }
  }

  private final class Reader implements ImageReader.OnImageAvailableListener {
    private final QrReader decoder = new QrReader();
    private final int current;
    private long next;
    Reader(int current) { this.current = current; }

    @Override public void onImageAvailable(ImageReader source) {
      try (var image = source.acquireLatestImage()) {
        long now = SystemClock.elapsedRealtime();
        if (image == null || now < next) return;
        next = now + 240;
        var y = image.getPlanes()[0];
        if (y.getPixelStride() != 1) return;
        String code = decoder.read(y.getBuffer(), image.getWidth(), image.getHeight(), y.getRowStride());
        if (code != null) {
          next = Long.MAX_VALUE;
          runOnUiThread(() -> {
            if (!active || generation != current || isFinishing()) return;
            setResult(RESULT_OK, new Intent().putExtra("invitation", code));
            finish();
          });
        }
      } catch (RuntimeException ignored) {
        // Frames may be invalidated by a pause or a hardware interruption.
      }
    }
  }

  public void onSurfaceTextureAvailable(SurfaceTexture t, int w, int h) { startPreview(); }
  public boolean onSurfaceTextureDestroyed(SurfaceTexture t) { release(); return true; }
  public void onSurfaceTextureSizeChanged(SurfaceTexture t, int w, int h) { transform(); }
  public void onSurfaceTextureUpdated(SurfaceTexture t) {}
}
