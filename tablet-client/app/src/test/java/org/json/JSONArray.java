package org.json;

import java.util.List;

/**
 * Minimal org.json.JSONArray test shim for offline JVM unit tests (test source set only).
 */
public class JSONArray {
    private final List<Object> values;

    public JSONArray(String json) throws JSONException {
        this.values = new JSONTokener(json).parseRootArray();
    }

    JSONArray(List<Object> values) {
        this.values = values;
    }

    public int length() {
        return values.size();
    }

    public Object opt(int index) {
        if (index < 0 || index >= values.size()) {
            return null;
        }
        return values.get(index);
    }

    public JSONObject optJSONObject(int index) {
        Object val = opt(index);
        return (val instanceof JSONObject) ? (JSONObject) val : null;
    }
}
