package org.json;

import java.util.Map;

/**
 * Minimal org.json.JSONObject test shim for offline JVM unit tests (test source set only).
 */
public class JSONObject {
    public static final Object NULL = new Object() {
        @Override
        public boolean equals(Object o) {
            return o == this || o == null;
        }

        @Override
        public String toString() {
            return "null";
        }
    };

    private final Map<String, Object> values;

    @SuppressWarnings("unchecked")
    public JSONObject(String json) throws JSONException {
        this.values = (Map<String, Object>) new JSONTokener(json).parseRootObject();
    }

    JSONObject(Map<String, Object> values) {
        this.values = values;
    }

    public boolean has(String name) {
        return values.containsKey(name);
    }

    public boolean isNull(String name) {
        Object val = values.get(name);
        return val == null || val == NULL;
    }

    public Object opt(String name) {
        return values.get(name);
    }

    public JSONObject optJSONObject(String name) {
        Object val = values.get(name);
        return (val instanceof JSONObject) ? (JSONObject) val : null;
    }

    public JSONArray optJSONArray(String name) {
        Object val = values.get(name);
        return (val instanceof JSONArray) ? (JSONArray) val : null;
    }
}
