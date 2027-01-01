package dev.tieu.mobile;

import android.app.AlertDialog;
import android.content.Intent;
import android.text.InputFilter;
import android.text.InputType;
import android.text.method.PasswordTransformationMethod;
import android.view.Gravity;
import android.view.View;
import android.view.inputmethod.EditorInfo;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.ScrollView;
import android.widget.Toast;
import java.io.IOException;

/** The invitation exists only in the scanner result or the current dialog. */
final class Pairing {
  private final MainActivity owner;
  private final Ui ui;
  private AlertDialog current;

  Pairing(MainActivity owner, Ui ui) {
    this.owner = owner;
    this.ui = ui;
  }

  void close() {
    if (current != null) current.dismiss();
    current = null;
  }

  void manual() {
    close();
    var body = ui.box(false);
    ui.pad(body, 24, 10);
    ui.put(body, ui.label("输入电脑端显示的完整配对串。请勿转发给他人。", 14, ui.dim, false), 0);
    var field = new EditText(owner);
    field.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD
        | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
    field.setSingleLine();
    field.setTransformationMethod(PasswordTransformationMethod.getInstance());
    field.setTextDirection(View.TEXT_DIRECTION_LTR);
    field.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
    field.setMinHeight(ui.dp(48));
    field.setHint("配对串");
    field.setFilters(new InputFilter[]{new InputFilter.LengthFilter(161)});
    field.setSaveEnabled(false);
    field.setImeOptions(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING | EditorInfo.IME_ACTION_DONE);
    ui.put(body, field, 10);
    var scroll = new ScrollView(owner);
    scroll.addView(body);
    var dialog = ui.protect(new AlertDialog.Builder(owner)
        .setTitle("手动输入")
        .setView(scroll)
        .setNegativeButton("取消", null)
        .setPositiveButton("下一步", null).create());
    dialog.setOnDismissListener(d -> {
      field.setText("");
      if (current == d) current = null;
    });
    current = dialog;
    dialog.show();
    dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
      String code = field.getText().toString();
      if (!confirm(code)) field.setError("配对串无效，请检查后重试");
    });
    field.setOnEditorActionListener((v, id, event) -> {
      if (id != EditorInfo.IME_ACTION_DONE) return false;
      dialog.getButton(AlertDialog.BUTTON_POSITIVE).performClick();
      return true;
    });
    field.requestFocus();
  }

  void scanned(Intent result) {
    String code = result.getStringExtra("invitation");
    result.removeExtra("invitation");
    if (!confirm(code)) Toast.makeText(owner, "请扫描贴友桌面版的配对码", Toast.LENGTH_SHORT).show();
  }

  private boolean confirm(String code) {
    Peer peer;
    try { peer = Peer.parse(code); }
    catch (IOException invalid) { return false; }
    close();
    var body = ui.box(false);
    ui.pad(body, 24, 8);
    ui.put(body, ui.label("电脑地址  " + peer.host, 16, ui.ink, true), 4);
    ui.put(body, ui.label("请核对电脑地址。配对后，电脑新复制的文字会自动保存到手机。手机默认只手动发送，不会自动替换剪贴板。", 14, ui.dim, false), 10);
    var history = new CheckBox(owner);
    history.setText("同步已有历史");
    history.setMinHeight(ui.dp(48));
    history.setSaveEnabled(false);
    ui.put(body, history, 10);
    ui.put(body, ui.label("将本机贴友最近 500 条符合条件的记录发送至这台电脑。敏感内容过滤可能有遗漏。", 13, ui.dim, false), 0);
    var scroll = new ScrollView(owner);
    scroll.addView(body);
    current = ui.protect(new AlertDialog.Builder(owner)
        .setTitle("连接这台电脑？")
        .setView(scroll)
        .setNegativeButton("取消", null)
        .setPositiveButton("确认配对", (dialog, which) -> owner.pair(code, history.isChecked())).create());
    current.setOnDismissListener(d -> { if (current == d) current = null; });
    current.show();
    return true;
  }
}
