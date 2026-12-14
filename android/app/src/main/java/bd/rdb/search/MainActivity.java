package bd.rdb.search;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.MediaStore;
import android.text.Editable;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.View;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

/**
 * RDB Search for Android - instant file search on your phone.
 * Free and open source by RDB.BD, Apache License 2.0.
 * Credit to RDB.BD must be kept.
 * Support our non-profit work: https://rdb-bd.github.io/donate/
 */
public class MainActivity extends Activity {

    private static final int REQ_PERMS = 1;
    private final List<String> names = new ArrayList<>();
    private final List<String> paths = new ArrayList<>();
    private final List<Uri> uris = new ArrayList<>();
    private ArrayAdapter<String> adapter;
    private TextView status;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(Color.rgb(250, 248, 243));
        int pad = dp(20);
        root.setPadding(pad, pad, pad, pad);

        LinearLayout header = new LinearLayout(this);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);

        TextView title = new TextView(this);
        title.setText("RDB Search");
        title.setTextSize(26);
        title.setTextColor(Color.rgb(20, 22, 19));
        title.setLayoutParams(new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        header.addView(title);

        Button donation = new Button(this);
        donation.setText("Donation");
        donation.setTextColor(Color.rgb(11, 93, 59));
        donation.setOnClickListener(v -> {
            try {
                startActivity(new Intent(Intent.ACTION_VIEW,
                        Uri.parse("https://rdb-bd.github.io/donate/")));
            } catch (Exception ignored) { }
        });
        header.addView(donation);
        root.addView(header);

        TextView subtitle = new TextView(this);
        subtitle.setText("INSTANT FILE SEARCH  ·  FREE  ·  BY RDB.BD");
        subtitle.setTextSize(11);
        subtitle.setTextColor(Color.rgb(107, 111, 102));
        subtitle.setPadding(0, dp(4), 0, dp(16));
        root.addView(subtitle);

        EditText search = new EditText(this);
        search.setHint("Search files on this phone...");
        search.setSingleLine(true);
        root.addView(search);

        status = new TextView(this);
        status.setTextColor(Color.rgb(107, 111, 102));
        status.setPadding(0, dp(10), 0, dp(6));
        root.addView(status);

        ListView list = new ListView(this);
        adapter = new ArrayAdapter<>(this,
                android.R.layout.simple_list_item_2,
                android.R.id.text1, names) {
            @Override
            public View getView(int pos, View convert, android.view.ViewGroup parent) {
                View v = super.getView(pos, convert, parent);
                TextView t1 = v.findViewById(android.R.id.text1);
                TextView t2 = v.findViewById(android.R.id.text2);
                t1.setText(names.get(pos));
                t2.setText(paths.get(pos));
                t2.setTextSize(11);
                return v;
            }
        };
        list.setAdapter(adapter);
        list.setOnItemClickListener((parent, view, pos, id) -> {
            try {
                Uri uri = uris.get(pos);
                String mime = getContentResolver().getType(uri);
                Intent open = new Intent(Intent.ACTION_VIEW);
                open.setDataAndType(uri, mime != null ? mime : "*/*");
                open.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                startActivity(Intent.createChooser(open, "Open with"));
            } catch (Exception e) {
                Toast.makeText(this, "No app found to open this file",
                        Toast.LENGTH_LONG).show();
            }
        });
        root.addView(list, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f));

        setContentView(root);

        search.addTextChangedListener(new TextWatcher() {
            public void beforeTextChanged(CharSequence s, int a, int b, int c) { }
            public void onTextChanged(CharSequence s, int a, int b, int c) {
                runSearch(s.toString().trim());
            }
            public void afterTextChanged(Editable s) { }
        });

        if (hasPermissions()) {
            runSearch("");
        } else {
            requestPermissions(neededPermissions(), REQ_PERMS);
        }
    }

    private int dp(int v) {
        return (int) (v * getResources().getDisplayMetrics().density);
    }

    private String[] neededPermissions() {
        if (Build.VERSION.SDK_INT >= 33) {
            return new String[]{
                    Manifest.permission.READ_MEDIA_IMAGES,
                    Manifest.permission.READ_MEDIA_VIDEO,
                    Manifest.permission.READ_MEDIA_AUDIO};
        }
        return new String[]{Manifest.permission.READ_EXTERNAL_STORAGE};
    }

    private boolean hasPermissions() {
        for (String p : neededPermissions()) {
            if (checkSelfPermission(p) != PackageManager.PERMISSION_GRANTED) {
                return false;
            }
        }
        return true;
    }

    @Override
    public void onRequestPermissionsResult(int code, String[] perms, int[] results) {
        super.onRequestPermissionsResult(code, perms, results);
        runSearch("");
    }

    private void runSearch(String query) {
        names.clear();
        paths.clear();
        uris.clear();
        Uri uri = MediaStore.Files.getContentUri("external");
        String[] projection = {
                MediaStore.Files.FileColumns._ID,
                MediaStore.Files.FileColumns.DISPLAY_NAME,
                MediaStore.Files.FileColumns.DATA};
        String selection = null;
        String[] args = null;
        if (!query.isEmpty()) {
            selection = MediaStore.Files.FileColumns.DISPLAY_NAME + " LIKE ?";
            args = new String[]{"%" + query + "%"};
        }
        try (Cursor c = getContentResolver().query(uri, projection,
                selection, args,
                MediaStore.Files.FileColumns.DATE_MODIFIED + " DESC")) {
            if (c != null) {
                int idCol = c.getColumnIndexOrThrow(projection[0]);
                int nameCol = c.getColumnIndexOrThrow(projection[1]);
                int dataCol = c.getColumnIndexOrThrow(projection[2]);
                while (c.moveToNext() && names.size() < 500) {
                    String name = c.getString(nameCol);
                    String path = c.getString(dataCol);
                    if (name != null && path != null) {
                        names.add(name);
                        paths.add(path);
                        uris.add(Uri.withAppendedPath(uri,
                                String.valueOf(c.getLong(idCol))));
                    }
                }
            }
        } catch (Exception e) {
            status.setText("Permission needed to search files on this phone.");
            adapter.notifyDataSetChanged();
            return;
        }
        status.setText(names.size() + " file(s) found");
        adapter.notifyDataSetChanged();
    }
}
