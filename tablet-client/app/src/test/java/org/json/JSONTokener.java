package org.json;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Minimal RFC 8259 JSON parser for offline JVM unit tests (test source set only).
 */
final class JSONTokener {
    private final String input;
    private int pos;

    JSONTokener(String input) {
        this.input = input != null ? input : "";
        this.pos = 0;
    }

    Object parseRootObject() throws JSONException {
        skipWhitespace();
        if (pos >= input.length() || input.charAt(pos) != '{') {
            throw new JSONException("Expected '{' at position " + pos);
        }
        Map<String, Object> map = readObject();
        skipWhitespace();
        if (pos != input.length()) {
            throw new JSONException("Unexpected trailing content at position " + pos);
        }
        return map;
    }

    List<Object> parseRootArray() throws JSONException {
        skipWhitespace();
        if (pos >= input.length() || input.charAt(pos) != '[') {
            throw new JSONException("Expected '[' at position " + pos);
        }
        List<Object> list = readArray();
        skipWhitespace();
        if (pos != input.length()) {
            throw new JSONException("Unexpected trailing content at position " + pos);
        }
        return list;
    }

    private Object readValue() throws JSONException {
        skipWhitespace();
        if (pos >= input.length()) {
            throw new JSONException("Unexpected end of JSON input");
        }
        char c = input.charAt(pos);
        switch (c) {
            case '{':
                return new JSONObject(readObject());
            case '[':
                return new JSONArray(readArray());
            case '"':
                return readString();
            case 't':
                expectLiteral("true");
                return Boolean.TRUE;
            case 'f':
                expectLiteral("false");
                return Boolean.FALSE;
            case 'n':
                expectLiteral("null");
                return JSONObject.NULL;
            default:
                if (c == '-' || (c >= '0' && c <= '9')) {
                    return readNumber();
                }
                throw new JSONException("Unexpected char '" + c + "' at position " + pos);
        }
    }

    private Map<String, Object> readObject() throws JSONException {
        expectChar('{');
        Map<String, Object> map = new LinkedHashMap<>();
        skipWhitespace();
        if (peek('}')) {
            pos++;
            return map;
        }
        while (true) {
            skipWhitespace();
            if (!peek('"')) {
                throw new JSONException("Expected string key at position " + pos);
            }
            String key = readString();
            skipWhitespace();
            expectChar(':');
            Object val = readValue();
            map.put(key, val);
            skipWhitespace();
            if (peek('}')) {
                pos++;
                return map;
            }
            expectChar(',');
        }
    }

    private List<Object> readArray() throws JSONException {
        expectChar('[');
        List<Object> list = new ArrayList<>();
        skipWhitespace();
        if (peek(']')) {
            pos++;
            return list;
        }
        while (true) {
            list.add(readValue());
            skipWhitespace();
            if (peek(']')) {
                pos++;
                return list;
            }
            expectChar(',');
        }
    }

    private String readString() throws JSONException {
        expectChar('"');
        StringBuilder sb = new StringBuilder();
        while (pos < input.length()) {
            char c = input.charAt(pos++);
            if (c == '"') {
                return sb.toString();
            }
            if (c == '\\') {
                if (pos >= input.length()) {
                    throw new JSONException("Unterminated escape sequence");
                }
                char esc = input.charAt(pos++);
                switch (esc) {
                    case '"': sb.append('"'); break;
                    case '\\': sb.append('\\'); break;
                    case '/': sb.append('/'); break;
                    case 'b': sb.append('\b'); break;
                    case 'f': sb.append('\f'); break;
                    case 'n': sb.append('\n'); break;
                    case 'r': sb.append('\r'); break;
                    case 't': sb.append('\t'); break;
                    case 'u':
                        if (pos + 4 > input.length()) {
                            throw new JSONException("Truncated unicode escape");
                        }
                        String hex = input.substring(pos, pos + 4);
                        pos += 4;
                        try {
                            sb.append((char) Integer.parseInt(hex, 16));
                        } catch (NumberFormatException e) {
                            throw new JSONException("Invalid unicode escape: " + hex, e);
                        }
                        break;
                    default:
                        throw new JSONException("Invalid escape '\\" + esc + "'");
                }
            } else if (c < 0x20) {
                throw new JSONException("Unescaped control char in string");
            } else {
                sb.append(c);
            }
        }
        throw new JSONException("Unterminated string");
    }

    private Number readNumber() throws JSONException {
        int start = pos;
        if (peek('-')) {
            pos++;
        }
        int digitsStart = pos;
        while (pos < input.length() && Character.isDigit(input.charAt(pos))) {
            pos++;
        }
        if (pos == digitsStart) {
            throw new JSONException("Invalid number at position " + start);
        }
        boolean isFloat = false;
        if (peek('.')) {
            isFloat = true;
            pos++;
            int fracStart = pos;
            while (pos < input.length() && Character.isDigit(input.charAt(pos))) {
                pos++;
            }
            if (pos == fracStart) {
                throw new JSONException("Invalid fractional number at position " + start);
            }
        }
        if (peek('e') || peek('E')) {
            isFloat = true;
            pos++;
            if (peek('+') || peek('-')) {
                pos++;
            }
            int expStart = pos;
            while (pos < input.length() && Character.isDigit(input.charAt(pos))) {
                pos++;
            }
            if (pos == expStart) {
                throw new JSONException("Invalid exponent at position " + start);
            }
        }
        String token = input.substring(start, pos);
        try {
            if (isFloat) {
                return Double.valueOf(token);
            }
            long l = Long.parseLong(token);
            if (l >= Integer.MIN_VALUE && l <= Integer.MAX_VALUE) {
                return Integer.valueOf((int) l);
            }
            return Long.valueOf(l);
        } catch (NumberFormatException e) {
            throw new JSONException("Malformed number: " + token, e);
        }
    }

    private void expectLiteral(String lit) throws JSONException {
        if (!input.startsWith(lit, pos)) {
            throw new JSONException("Expected '" + lit + "' at position " + pos);
        }
        pos += lit.length();
    }

    private void expectChar(char expected) throws JSONException {
        if (pos >= input.length() || input.charAt(pos) != expected) {
            throw new JSONException("Expected '" + expected + "' at position " + pos);
        }
        pos++;
    }

    private boolean peek(char c) {
        return pos < input.length() && input.charAt(pos) == c;
    }

    private void skipWhitespace() {
        while (pos < input.length()) {
            char c = input.charAt(pos);
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
                pos++;
            } else {
                break;
            }
        }
    }
}
