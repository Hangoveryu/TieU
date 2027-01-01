package dev.tieu.mobile;

import android.app.AlertDialog;
import android.text.Editable;
import android.text.InputType;
import android.text.TextUtils;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.widget.BaseAdapter;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.ImageButton;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.Collections;
import java.util.List;

/** Recycle row views and ignore stale results when search and synchronization overlap. */
final class Timeline extends BaseAdapter {
  private final MainActivity owner;
  private final Ui ui;
  private final Sync sync;
  private final EditText search;
  private final TextView empty;
  private final ListView list;
  private final Runnable reload = this::refresh;
  private List<Sync.Row> items = Collections.emptyList();
  private AlertDialog dialog;
  private int generation;

  Timeline(MainActivity owner, Ui ui, Sync sync, LinearLayout parent) {
    this.owner = owner;
    this.ui = ui;
    this.sync = sync;
    var box = ui.box(true);
    box.setBackground(ui.shape(ui.panel, 12, true));
    box.setPadding(ui.dp(14), 0, 0, 0);
    search = new EditText(owner);
    search.setTextSize(15);
    search.setTextColor(ui.ink);
    search.setHintTextColor(ui.dim);
    search.setHint("搜索历史");
    search.setBackground(null);
    search.setMinHeight(ui.dp(48));
    search.setSingleLine();
    search.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
    search.setImeOptions(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING | EditorInfo.IME_ACTION_SEARCH);
    search.setSaveEnabled(false);
    var glass = owner.getDrawable(R.drawable.ic_search).mutate();
    glass.setTint(ui.dim);
    search.setCompoundDrawablesRelativeWithIntrinsicBounds(glass, null, null, null);
    search.setCompoundDrawablePadding(ui.dp(8));
    Ui.grow(box, search);
    ImageButton clear = ui.icon(R.drawable.ic_close, "清除搜索", v -> search.setText(""));
    clear.setVisibility(View.INVISIBLE);
    box.addView(clear);
    ui.put(parent, box, 12);
    search.addTextChangedListener(new TextWatcher() {
      public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
      public void onTextChanged(CharSequence s, int start, int before, int count) {}
      public void afterTextChanged(Editable value) {
        clear.setVisibility(value.length() == 0 ? View.INVISIBLE : View.VISIBLE);
        generation++;
        search.removeCallbacks(reload);
        search.postDelayed(reload, 110);
      }
    });
    var frame = new FrameLayout(owner);
    Ui.grow(parent, frame);
    list = new ListView(owner);
    list.setDivider(null);
    list.setDividerHeight(ui.dp(9));
    list.setSelector(android.R.color.transparent);
    list.setClipToPadding(false);
    list.setPadding(0, ui.dp(12), 0, ui.dp(14));
    list.setAdapter(this);
    list.setOnItemClickListener((p, view, index, id) -> owner.copy(items.get(index).text));
    list.setOnItemLongClickListener((p, view, index, id) -> {
      show(items.get(index));
      return true;
    });
    frame.addView(list);
    empty = ui.label("", 15, ui.dim, false);
    empty.setGravity(Gravity.CENTER);
    frame.addView(empty);
    list.setEmptyView(empty);
  }

  void refresh() {
    int revision = ++generation;
    String filter = search.getText().toString();
    sync.history(filter, rows -> {
      if (revision != generation || owner.isDestroyed()) return;
      empty.setText(filter.isEmpty() ? "还没有记录\n保存的文字与链接会出现在这里" : "没有找到匹配的记录");
      if (items.equals(rows)) return;
      boolean top = list.getFirstVisiblePosition() == 0 && (list.getChildAt(0) == null
          || list.getChildAt(0).getTop() >= list.getPaddingTop());
      items = rows;
      notifyDataSetChanged();
      if (top) list.setSelection(0);
    });
  }

  void stop() {
    generation++;
    search.removeCallbacks(reload);
    if (dialog != null) dialog.dismiss();
  }

  @Override public int getCount() { return items.size(); }
  @Override public Sync.Row getItem(int index) { return items.get(index); }
  @Override public long getItemId(int index) { return getItem(index).id; }
  @Override public boolean hasStableIds() { return true; }

  @Override public View getView(int position, View recycled, ViewGroup parent) {
    Cell cell = recycled == null ? new Cell() : (Cell) recycled.getTag();
    Sync.Row item = getItem(position);
    cell.item = item;
    cell.body.setText(item.text);
    cell.meta.setText(description(item));
    cell.meta.setTextColor(item.remote ? ui.blue : ui.dim);
    return cell.root;
  }

  private final class Cell {
    Sync.Row item;
    final LinearLayout root = ui.box(true);
    final TextView meta = ui.label("", 12, ui.dim, false);
    final TextView body = ui.label("", 16, ui.ink, false);
    Cell() {
      root.setTag(this);
      root.setBackground(ui.touch(ui.panel, 12, true));
      root.setDescendantFocusability(ViewGroup.FOCUS_BLOCK_DESCENDANTS);
      var text = ui.box(false);
      text.setPadding(ui.dp(15), ui.dp(10), 0, ui.dp(12));
      body.setMaxLines(3);
      body.setEllipsize(TextUtils.TruncateAt.END);
      text.addView(meta);
      ui.put(text, body, 4);
      Ui.grow(root, text);
      var more = ui.icon(R.drawable.ic_more, "查看全文或删除", v -> show(item));
      more.setFocusable(false);
      root.addView(more);
    }
  }

  private String description(Sync.Row item) {
    return (item.remote ? "电脑" : "手机") + "   ·   " + Ui.localTime(item.createdAt);
  }

  private void show(Sync.Row item) {
    ScrollView scroll = new ScrollView(owner);
    TextView text = ui.label(item.text, 16, ui.ink, false);
    ui.pad(text, 24, 12);
    scroll.addView(text);
    dialog = ui.protect(new AlertDialog.Builder(owner).setTitle(description(item))
        .setView(scroll)
        .setNeutralButton("删除", (d, i) -> confirmDelete(item.id))
        .setNegativeButton("关闭", null)
        .setPositiveButton("复制", (d, i) -> owner.copyAfterDismiss(item.text))
        .create());
    dialog.setOnDismissListener(d -> { if (d == dialog) dialog = null; });
    dialog.show();
    dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setTextColor(ui.warn);
  }

  private void confirmDelete(long id) {
    dialog = ui.protect(new AlertDialog.Builder(owner).setTitle("删除这条记录？")
        .setMessage("删除后无法撤销。已经同步到电脑的副本会保留。")
        .setNegativeButton("取消", null)
        .setPositiveButton("删除", (d, i) -> sync.delete(id)).create());
    dialog.setOnDismissListener(d -> { if (d == dialog) dialog = null; });
    dialog.show();
    dialog.getButton(AlertDialog.BUTTON_POSITIVE).setTextColor(ui.warn);
  }
}
