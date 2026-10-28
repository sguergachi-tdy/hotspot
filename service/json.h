#pragma once
// Minimal streaming JSON writer (objects, arrays, strings, numbers, bools).

#include <charconv>
#include <cmath>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace hs {

class JsonWriter {
 public:
  JsonWriter& beginObject() { return open('{'); }
  JsonWriter& endObject() { return close('}'); }
  JsonWriter& beginArray() { return open('['); }
  JsonWriter& endArray() { return close(']'); }

  JsonWriter& key(std::string_view name) {
    separate();
    appendString(name);
    out_ += ':';
    afterKey_ = true;
    return *this;
  }

  JsonWriter& value(std::string_view text) {
    separate();
    appendString(text);
    return *this;
  }
  JsonWriter& value(const std::string& text) { return value(std::string_view(text)); }
  JsonWriter& value(const char* text) { return value(std::string_view(text)); }
  JsonWriter& value(bool flag) {
    separate();
    out_ += flag ? "true" : "false";
    return *this;
  }
  JsonWriter& value(double number) {
    separate();
    if (!std::isfinite(number)) number = 0;
    char buffer[48];
    const auto result = std::to_chars(buffer, buffer + sizeof(buffer), number, std::chars_format::fixed, 2);
    out_.append(buffer, result.ptr);
    return *this;
  }
  JsonWriter& value(int64_t number) { return integer(number); }
  JsonWriter& value(uint64_t number) { return integer(number); }
  JsonWriter& value(int number) { return integer(number); }
  JsonWriter& value(uint32_t number) { return integer(number); }

  template <class T>
  JsonWriter& field(std::string_view name, const T& v) {
    key(name);
    return value(v);
  }

  const std::string& str() const { return out_; }

 private:
  template <class T>
  JsonWriter& integer(T number) {
    separate();
    char buffer[24];
    const auto result = std::to_chars(buffer, buffer + sizeof(buffer), number);
    out_.append(buffer, result.ptr);
    return *this;
  }

  JsonWriter& open(char bracket) {
    separate();
    out_ += bracket;
    firstInScope_.push_back(true);
    return *this;
  }

  JsonWriter& close(char bracket) {
    out_ += bracket;
    if (!firstInScope_.empty()) firstInScope_.pop_back();
    return *this;
  }

  void separate() {
    if (afterKey_) {
      afterKey_ = false;
      return;
    }
    if (firstInScope_.empty()) return;
    if (!firstInScope_.back()) out_ += ',';
    firstInScope_.back() = false;
  }

  void appendString(std::string_view text) {
    static constexpr char kHex[] = "0123456789abcdef";
    out_ += '"';
    for (const char c : text) {
      const auto byte = static_cast<unsigned char>(c);
      if (c == '"' || c == '\\') {
        out_ += '\\';
        out_ += c;
      } else if (byte < 0x20) {
        out_ += "\\u00";
        out_ += kHex[byte >> 4];
        out_ += kHex[byte & 0xF];
      } else {
        out_ += c;
      }
    }
    out_ += '"';
  }

  std::string out_;
  std::vector<bool> firstInScope_;
  bool afterKey_ = false;
};

}  // namespace hs
