// ESP8266 WiFi clock: shows live Grok, Codex, and Gemini working status and
// usage quota, polled from the desktop bridge.
//
// Display: 240x240 SPI ST7789 (TFT_eSPI). Pin mapping is set via build_flags
// in platformio.ini - edit those if your wiring differs.

#include <Arduino.h>
#include <ESP8266WiFi.h>
#include <ESP8266WebServer.h>
#include <ESP8266HTTPClient.h>
#include <WiFiClient.h>
#include <WiFiManager.h>
#include <LittleFS.h>
#include <ArduinoJson.h>
#include <TFT_eSPI.h>
#include <AnimatedGIF.h>

#include "config.h"
#include "img/claude_sprite.h"
#include "img/codex_sprite.h"
#include "img/codex_logo.h"
#include "img/gemini_sprite.h"
#include "img/gemini_logo.h"

TFT_eSPI tft = TFT_eSPI();
ESP8266WebServer webServer(80);

// ---------- custom sprite storage (LittleFS) ----------
// Custom uploads replace the compiled-in default animation without needing a
// firmware rebuild. You POST a raw .gif straight to /sprite/claude or
// /sprite/codex (the device serves its own upload page at "/"); the ESP8266
// decodes and rescales the GIF *on-device* (AnimatedGIF, line-by-line so it
// never needs a full-canvas buffer) into the wire format below, which the
// display path then reads back frame-by-frame:
//   [1 byte frame count][frame0 bytes][frame1 bytes]...
// Each frame is exactly CLAUDE_SPRITE_W x H (or CODEX_SPRITE_W x H) RGB565
// pixels, byte order matching tools/convert_sprites.py's to_rgb565() so the
// compiled-in defaults and custom uploads share one draw path.
const char *CLAUDE_SPRITE_FILE = "/c.bin";
const char *CODEX_SPRITE_FILE = "/x.bin";
const char *GEMINI_SPRITE_FILE = "/g.bin";
const char *CLAUDE_GIF_FILE = "/c.gif"; // raw upload, decoded then removed
const char *CODEX_GIF_FILE = "/x.gif";
const char *GEMINI_GIF_FILE = "/g.gif";
const int MAX_CUSTOM_FRAMES = 8;
const size_t CLAUDE_FRAME_BYTES = (size_t)CLAUDE_SPRITE_W * CLAUDE_SPRITE_H * 2;
const size_t CODEX_FRAME_BYTES = (size_t)CODEX_SPRITE_W * CODEX_SPRITE_H * 2;
const size_t GEMINI_FRAME_BYTES = (size_t)GEMINI_SPRITE_W * GEMINI_SPRITE_H * 2;

// We never hold a whole sprite frame in RAM. Decoding a GIF needs ~24KB of
// heap for AnimatedGIF's own buffers, which wouldn't fit alongside a static
// full-frame buffer (a 120x120 frame is ~28KB) on the ESP8266's ~80KB. So both
// the display path and the decoder work one screen-row at a time through these
// two small scratch rows (SCREEN_W is the widest we ever need).
uint16_t rowBuf[SCREEN_W];     // current row being drawn / decoded
uint16_t prevRowBuf[SCREEN_W]; // decode only: same row from the previous frame

bool claudeCustom = false;
int claudeCustomFrames = 0;
bool codexCustom = false;
int codexCustomFrames = 0;
bool geminiCustom = false;
int geminiCustomFrames = 0;
uint32_t spriteRev = 0; // bumped on upload/reset so the Mac mirror re-fetches

const int SCREEN_CX = 120, SCREEN_CY = 120;
const int RING_MARGIN = 4;      // inset from screen edge
const int RING_THICKNESS = 10;  // ring bar thickness
const unsigned long ANIM_INTERVAL_MS = 120;  // sprite frame advance
const unsigned long FLASH_INTERVAL_MS = 400; // "urgent" flash speed
const unsigned long ALERT_FLASH_INTERVAL_MS = 180; // approval/question fast strobe
const unsigned long ALERT_ROTATE_MS = 3000;        // rotate tied alerting apps
const unsigned long SWITCH_IDLE_MS = 12000;  // neither working: alternate slow
const unsigned long UP_IDLE_MS = 12000;      // auto mode: how long the UP slot holds
const int ALERT_OUTER_THICK = 7, ALERT_INNER_THICK = 7; // total 14px (0..13)
const uint16_t COLOR_ELEC_BLUE = 0x021F;

enum AttentionKind { ATTN_NONE = 0, ATTN_APPROVAL = 1, ATTN_QUESTION = 2 };
// A working/idle flip only counts once it has held this long. The bridge polls
// every 5s, so a change has to survive into a second poll before it can move
// the screen - single-poll blips between turns no longer bounce the pet.
const unsigned long WORK_DEBOUNCE_MS = 8000;
// Floor on how long an app keeps the screen after a status-driven switch, so
// two apps flipping in opposite directions cannot swap it instantly. A
// needs-input prompt still overrides this.
const unsigned long MIN_HOLD_MS = 3000;

enum ActiveApp { APP_CLAUDE, APP_CODEX, APP_GEMINI };
ActiveApp currentApp = APP_CLAUDE;
unsigned long lastSwitchMs = 0;
unsigned long bridgeEpoch = 0;     // /status ts, Unix seconds from the host
unsigned long bridgeEpochAtMs = 0; // millis() when that timestamp arrived
// /status cn_trading_day: the bridge owns the exchange holiday table. The flag
// only counts for the Beijing day it was sent on; any other day (or an older
// bridge that never sends it) falls back to the plain weekday rule.
int tradingDayFlag = -1;            // -1 unknown, 0 closed, 1 trading
unsigned long tradingDayIndex = 0;  // Beijing days since the Unix epoch
// Auto mode's idle rotation is Grok -> Codex -> Gemini -> UP -> Grok. While on
// the UP slot currentApp stays where it was and effectiveMode() returns MODE_UP.
bool upTurn = false;

// Display override, settable from the desktop app via POST /api/display or USB:
// auto = follow working status, claude/codex = pin that app on screen,
// stock/up = show bridge-rendered information instead of the pet.
enum DisplayMode { MODE_AUTO, MODE_CLAUDE, MODE_CODEX, MODE_GEMINI, MODE_STOCK, MODE_UP };
DisplayMode displayMode = MODE_AUTO;
DisplayMode lastEffectiveMode = MODE_AUTO;

// ---------- stock watchlist mode state ----------
// Rows come pre-formatted from the bridge (GET /stock or serial #STOCK):
// ASCII code + price/pct strings + up flag, so the firmware just paints.
const unsigned long STOCK_POLL_INTERVAL_MS = 5000;
const int MAX_STOCKS = 4;
struct StockRow {
  String code, price, pct;
  int up = 0; // 1 rising (red, CN convention) / -1 falling (green) / 0 flat
};
StockRow stocks[MAX_STOCKS];
int stockCount = 0;
bool stockEverLoaded = false;
bool stockDirty = false;
bool stockChromeDrawn = false;
String stockLastCode[MAX_STOCKS]; // top line (code + CJK name strip)
String stockLastVal[MAX_STOCKS];  // value line (price + pct)
unsigned long lastStockPollMs = 0;
// CJK names come as Mac-rendered RGB565 strips (GET /stock/names.raw, one
// 156x16 strip per row) - names_rev says when to re-fetch. -1 = not drawn.
const int STOCK_NAME_W = 156, STOCK_NAME_H = 16;
int stockNamesRev = -1;
int stockNamesDrawnRev = -1;

// The HTTP route above needs WiFi. A USB-only clock therefore showed stock
// codes with the names permanently missing, so the bridge can also push the
// same strips down the serial line, one PIXEL ROW per frame:
//   device -> bridge:  #WANTNAMES <rev>
//   bridge -> device:  #NAMES <rev> <count>, then #NAMEROW <rev> <strip> <row> <base64>
// A row is 156*2 = 312 bytes (416 base64 chars), so it fits serialLine[] and
// decodes into the same rowBuf drawStockNames() already blits from - no 15KB
// buffer, which this chip could not spare anyway.
uint16_t nameRowsSeen[MAX_STOCKS]; // bit r set once row r of that strip landed
int nameXferRev = -1;
int nameXferCount = 0;
unsigned long lastNamesRequestMs = 0;

bool wiredActive();                   // defined with the wired-link section
void requestNamesOverSerial(int rev); // ditto

int claudeFrame = 0;
int codexFrame = 0;
int geminiFrame = 0;
unsigned long lastAnimMs = 0;

bool flashOn = true;
unsigned long lastFlashMs = 0;

// Bridge host is not asked for during first-time WiFi setup: the Mac/Windows
// bridge discovers the device and pairs automatically (or set via /api/bridge).
String bridgeHost;

struct ClaudeStatus {
  String status = "unknown";
  long tokensToday = 0;
  int sessionMin = 0;
  int sessionWindowMin = 300;
  float fiveHourPct = -1; // real OAuth quota from the bridge, -1 = unknown
  int fiveHourResetMin = -1; // minutes until the 5h window resets
  float sevenDayPct = -1;
  int sevenDayResetMin = -1; // minutes until the credit window resets
  bool periodMonthly = false; // Grok credit window is monthly rather than weekly
  bool needsInput = false; // waiting on a permission/approval prompt
  AttentionKind attention = ATTN_NONE;
};

struct CodexStatus {
  String status = "unknown";
  long tokensToday = 0;
  float primaryPct = -1;
  int primaryResetMin = -1;
  float weeklyPct = -1;
  int weeklyResetMin = -1;
  bool needsInput = false;
  AttentionKind attention = ATTN_NONE;
};

// Same two windows as Codex: 5h in primary_*, weekly in weekly_*.
struct GeminiStatus {
  String status = "unknown";
  long tokensToday = 0;
  float primaryPct = -1;
  int primaryResetMin = -1;
  float weeklyPct = -1;
  int weeklyResetMin = -1;
  bool needsInput = false;
  AttentionKind attention = ATTN_NONE;
};

ClaudeStatus claudeStatus;
CodexStatus codexStatus;
GeminiStatus geminiStatus;

unsigned long lastPollMs = 0;
unsigned long lastSuccessMs = 0;
bool everPolled = false;
bool mainUiShown = false;      // false while the config-portal screen is up
bool webServerStarted = false; // deferred: port 80 clashes with the portal

// ---------- backlight brightness ----------
// The panel backlight (TFT_BL, active LOW) is PWM-dimmable — the vendor's own
// firmware does the same. 0 = off, 100 = full. Persisted so it survives reboot.

int brightness = BRIGHTNESS_DEFAULT; // persisted user level, 0-100
bool screenPowerOn = true;            // transient host lock/suspend state
bool attentionBoost = false;          // transient 100% backlight during approval/question

void applyBrightness() {
  // analogWriteRange(100) is set in setup(), so the duty value is just the
  // inverted percentage (active LOW: 0 duty = always LOW = full on).
  int outputBrightness = attentionBoost ? 100 : (screenPowerOn ? brightness : 0);
  analogWrite(TFT_BL, 100 - outputBrightness);
}

void setScreenPower(bool on) {
  if (screenPowerOn == on) return;
  screenPowerOn = on;
  applyBrightness();
}

void setAttentionBoost(bool boost) {
  if (attentionBoost == boost) return;
  attentionBoost = boost;
  applyBrightness();
}

void loadBrightness() {
  if (!LittleFS.exists(BRIGHTNESS_FILE)) return;
  File f = LittleFS.open(BRIGHTNESS_FILE, "r");
  if (!f) return;
  int v = f.readStringUntil('\n').toInt();
  f.close();
  if (v >= 0 && v <= 100) brightness = v;
}

void saveBrightness() {
  File f = LittleFS.open(BRIGHTNESS_FILE, "w");
  if (!f) return;
  f.println(brightness);
  f.close();
}

// ---------- persistence for the bridge host ----------

void loadBridgeHost() {
  if (LittleFS.exists(WIFI_CONFIG_FILE)) {
    File f = LittleFS.open(WIFI_CONFIG_FILE, "r");
    bridgeHost = f.readStringUntil('\n');
    bridgeHost.trim();
    f.close();
  }
}

void saveBridgeHost(const String &host) {
  File f = LittleFS.open(WIFI_CONFIG_FILE, "w");
  f.println(host);
  f.close();
}

// ---------- custom sprite loading ----------

// Checks LittleFS for a previously-uploaded custom sprite and validates its
// size before trusting it (frame count byte + exact expected byte length).
void loadCustomSpriteState() {
  claudeCustom = false;
  if (LittleFS.exists(CLAUDE_SPRITE_FILE)) {
    File f = LittleFS.open(CLAUDE_SPRITE_FILE, "r");
    if (f && f.size() >= 1) {
      uint8_t cnt = f.read();
      size_t expected = 1 + (size_t)cnt * CLAUDE_FRAME_BYTES;
      if (cnt > 0 && cnt <= MAX_CUSTOM_FRAMES && (size_t)f.size() == expected) {
        claudeCustom = true;
        claudeCustomFrames = cnt;
      }
    }
    if (f) f.close();
  }

  codexCustom = false;
  if (LittleFS.exists(CODEX_SPRITE_FILE)) {
    File f = LittleFS.open(CODEX_SPRITE_FILE, "r");
    if (f && f.size() >= 1) {
      uint8_t cnt = f.read();
      size_t expected = 1 + (size_t)cnt * CODEX_FRAME_BYTES;
      if (cnt > 0 && cnt <= MAX_CUSTOM_FRAMES && (size_t)f.size() == expected) {
        codexCustom = true;
        codexCustomFrames = cnt;
      }
    }
    if (f) f.close();
  }

  geminiCustom = false;
  if (LittleFS.exists(GEMINI_SPRITE_FILE)) {
    File f = LittleFS.open(GEMINI_SPRITE_FILE, "r");
    if (f && f.size() >= 1) {
      uint8_t cnt = f.read();
      size_t expected = 1 + (size_t)cnt * GEMINI_FRAME_BYTES;
      if (cnt > 0 && cnt <= MAX_CUSTOM_FRAMES && (size_t)f.size() == expected) {
        geminiCustom = true;
        geminiCustomFrames = cnt;
      }
    }
    if (f) f.close();
  }

  Serial.printf("[sprite] grok custom=%d frames=%d | codex custom=%d frames=%d | gemini custom=%d frames=%d\n",
                claudeCustom, claudeCustomFrames, codexCustom, codexCustomFrames, geminiCustom,
                geminiCustomFrames);
}

int claudeFrameCount() { return claudeCustom ? claudeCustomFrames : CLAUDE_SPRITE_FRAMES; }
int codexFrameCount() { return codexCustom ? codexCustomFrames : CODEX_SPRITE_FRAMES; }
int geminiFrameCount() { return geminiCustom ? geminiCustomFrames : GEMINI_SPRITE_FRAMES; }

// Draws one sprite frame centered on screen, one row at a time so we never
// need a full-frame buffer: each row comes either from the custom LittleFS
// file (streamed) or the compiled-in PROGMEM default (copied row-by-row).
void drawSpriteFrame(bool custom, const char *file, const uint16_t *const *progmemFrames, int frameIdx, int w,
                     int h, size_t frameBytes) {
  int x0 = SCREEN_CX - w / 2, y0 = SCREEN_CY - h / 2;
  size_t rowBytes = (size_t)w * 2;
  if (custom) {
    File f = LittleFS.open(file, "r");
    if (!f) return;
    f.seek(1 + (size_t)frameIdx * frameBytes);
    for (int r = 0; r < h; r++) {
      f.read((uint8_t *)rowBuf, rowBytes);
      tft.pushImage(x0, y0 + r, w, 1, rowBuf);
    }
    f.close();
  } else {
    const uint16_t *frame = progmemFrames[frameIdx];
    for (int r = 0; r < h; r++) {
      memcpy_P(rowBuf, frame + (size_t)r * w, rowBytes);
      tft.pushImage(x0, y0 + r, w, 1, rowBuf);
    }
  }
}

// ---------- helpers ----------

String formatTokens(long tokens) {
  if (tokens >= 1000000) {
    char buf[16];
    snprintf(buf, sizeof(buf), "%.1fM", tokens / 1000000.0);
    return String(buf);
  }
  if (tokens >= 1000) {
    char buf[16];
    snprintf(buf, sizeof(buf), "%.1fk", tokens / 1000.0);
    return String(buf);
  }
  return String(tokens);
}

// ---------- drawing ----------

void drawStaticChrome() {
  tft.fillScreen(TFT_BLACK);
}

// Bridge unreachable / data stale -> flashing red overrides everything else,
// matches the "urgent, look now" state from the reference signal-light design.
bool bridgeStale() {
  if (!everPolled) return true;
  return (millis() - lastSuccessMs) >= 2UL * BRIDGE_POLL_INTERVAL_MS;
}

AttentionKind appAttention(ActiveApp app) {
  if (app == APP_CODEX) return codexStatus.attention;
  if (app == APP_GEMINI) return geminiStatus.attention;
  return claudeStatus.attention;
}

AttentionKind currentAppAttention() { return appAttention(currentApp); }

bool anyAppNeedsInput() {
  return claudeStatus.needsInput || codexStatus.needsInput || geminiStatus.needsInput;
}

// True when the app currently on screen is waiting on a permission/approval
// prompt — drives the strong border flash.
bool currentAppNeedsInput() {
  return currentAppAttention() != ATTN_NONE;
}

// Working vs idle is now conveyed by the sprite animation itself (moving vs
// still), not by ring color. The ring just stays steady green, except
// bridge-stale which flashes red ("check it now") and overrides everything.
uint16_t currentStatusColor() {
  if (bridgeStale()) return flashOn ? TFT_RED : TFT_BLACK;
  return TFT_GREEN;
}

// The ring is skipped when nothing changed (see drawSquareRing) so the 5s
// poll doesn't visibly blank-and-repaint it. Anything that paints over the
// ring area must invalidate this cache.
float ringLastPct = -1000;
uint16_t ringLastColor = 1;

void drawRectBand(int inset, int thick, uint16_t color) {
  int side = SCREEN_W - 2 * inset;
  if (side <= 0 || thick <= 0) return;
  tft.fillRect(inset, inset, side, thick, color);                               // top
  tft.fillRect(inset, SCREEN_H - inset - thick, side, thick, color);             // bottom
  tft.fillRect(inset, inset, thick, side, color);                               // left
  tft.fillRect(SCREEN_W - inset - thick, inset, thick, side, color);             // right
}

// 14px dual-band thickened border (0..13) counter-alternating every 180ms:
// approval = Red <-> Yellow, question = Cyan <-> Electric Blue.
void drawAlertBorder(AttentionKind kind, bool phase) {
  ringLastPct = -1000; // ring got painted over; next ring draw must repaint
  uint16_t c1 = (kind == ATTN_QUESTION) ? TFT_CYAN : TFT_RED;
  uint16_t c2 = (kind == ATTN_QUESTION) ? COLOR_ELEC_BLUE : TFT_YELLOW;
  drawRectBand(0, ALERT_OUTER_THICK, phase ? c1 : c2);
  drawRectBand(ALERT_OUTER_THICK, ALERT_INNER_THICK, phase ? c2 : c1);
}

// Square progress ring hugging the screen edge. `pct` of the perimeter
// (clockwise from top-left) is drawn in `color`, the rest in dark grey.
void drawSquareRing(float pct, uint16_t color) {
  if (pct < 0) pct = 0;
  if (pct > 100) pct = 100;
  if (pct == ringLastPct && color == ringLastColor) return; // nothing changed
  ringLastPct = pct;
  ringLastColor = color;

  int x0 = RING_MARGIN, y0 = RING_MARGIN;
  int x1 = SCREEN_W - RING_MARGIN, y1 = SCREEN_H - RING_MARGIN;
  int side = x1 - x0;
  float perimeter = side * 4.0;

  // Unfilled track is drawn black (not grey) so it blends into the background
  // and only the active quota portion is visible - still needs to be actively
  // repainted each time though, to erase a previously longer fill if the
  // percentage drops (e.g. a quota window reset).
  tft.fillRect(x0, y0, side, RING_THICKNESS, TFT_BLACK);                  // top
  tft.fillRect(x1 - RING_THICKNESS, y0, RING_THICKNESS, side, TFT_BLACK); // right
  tft.fillRect(x0, y1 - RING_THICKNESS, side, RING_THICKNESS, TFT_BLACK); // bottom
  tft.fillRect(x0, y0, RING_THICKNESS, side, TFT_BLACK);                  // left

  // filled portion, clockwise: top -> right -> bottom -> left
  float remaining = perimeter * (pct / 100.0);
  if (remaining <= 0) return;

  float seg = min(remaining, (float)side);
  tft.fillRect(x0, y0, (int)seg, RING_THICKNESS, color);
  remaining -= side;
  if (remaining <= 0) return;

  seg = min(remaining, (float)side);
  tft.fillRect(x1 - RING_THICKNESS, y0, RING_THICKNESS, (int)seg, color);
  remaining -= side;
  if (remaining <= 0) return;

  seg = min(remaining, (float)side);
  tft.fillRect(x1 - (int)seg, y1 - RING_THICKNESS, (int)seg, RING_THICKNESS, color);
  remaining -= side;
  if (remaining <= 0) return;

  seg = min(remaining, (float)side);
  tft.fillRect(x0, y1 - (int)seg, RING_THICKNESS, (int)seg, color);
}

void drawClaudeSprite(int frameIdx) {
  drawSpriteFrame(claudeCustom, CLAUDE_SPRITE_FILE, claude_sprite_frames, frameIdx, CLAUDE_SPRITE_W,
                  CLAUDE_SPRITE_H, CLAUDE_FRAME_BYTES);
}

void drawCodexSprite(int frameIdx) {
  drawSpriteFrame(codexCustom, CODEX_SPRITE_FILE, codex_sprite_frames, frameIdx, CODEX_SPRITE_W, CODEX_SPRITE_H,
                  CODEX_FRAME_BYTES);
}

void drawGeminiSprite(int frameIdx) {
  drawSpriteFrame(geminiCustom, GEMINI_SPRITE_FILE, gemini_sprite_frames, frameIdx, GEMINI_SPRITE_W,
                  GEMINI_SPRITE_H, GEMINI_FRAME_BYTES);
}

String pctText(float pct) {
  return pct >= 0 ? String((int)pct) + "%" : "-";
}

// Quota readout below the sprite: two columns ("5h" / "Wk"), small grey label
// over a big font-4 percentage. Values repaint only when their text changes
// (force = after a full-screen clear), so the 5s poll never flashes them.
const int QUOTA_LABEL_Y = 183, QUOTA_VALUE_Y = 199;
const int QUOTA_COL1_X = 70, QUOTA_COL2_X = 170;
String lastQuota5h, lastQuotaWk;

// pushImage() colors must be pre-byte-swapped (this firmware never enables
// setSwapBytes; see the sprite pipeline). Natural RGB565 -> wire order:
inline uint16_t swap565(uint16_t c) { return (uint16_t)((c << 8) | (c >> 8)); }

// ---- Nothing-phone-style dot-matrix font (NDot look) ----
// Every piece of ASCII text on the device renders as round dots on a fixed
// grid with visible gaps. Proportional: each glyph is up to 5 columns wide
// (w), 7 rows tall; rows top->bottom, bit (w-1) = leftmost column.
// Sizes used: pitch 2 / r 0 = small labels (h13), pitch 3 / r 1 = values
// (h21), pitch 4 / r 1 = reset corner (h27), pitch 6 / r 2 = countdown (h41).
struct DotGlyph {
  char c;
  uint8_t w;
  uint8_t rows[7];
};

const DotGlyph dotGlyphs[] = {
    {'0', 5, {0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110}},
    {'1', 5, {0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110}},
    {'2', 5, {0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b01000, 0b11111}},
    {'3', 5, {0b11111, 0b00010, 0b00100, 0b00010, 0b00001, 0b10001, 0b01110}},
    {'4', 5, {0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010}},
    {'5', 5, {0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110}},
    {'6', 5, {0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110}},
    {'7', 5, {0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000}},
    {'8', 5, {0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110}},
    {'9', 5, {0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100}},
    {'A', 5, {0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001}},
    {'B', 5, {0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110}},
    {'C', 5, {0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110}},
    {'D', 5, {0b11110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11110}},
    {'E', 5, {0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111}},
    {'F', 5, {0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000}},
    {'G', 5, {0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111}},
    {'H', 5, {0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001}},
    {'I', 3, {0b111, 0b010, 0b010, 0b010, 0b010, 0b010, 0b111}},
    {'J', 5, {0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100}},
    {'K', 5, {0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001}},
    {'L', 5, {0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111}},
    {'M', 5, {0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001}},
    {'N', 5, {0b10001, 0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001}},
    {'O', 5, {0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110}},
    {'P', 5, {0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000}},
    {'Q', 5, {0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101}},
    {'R', 5, {0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001}},
    {'S', 5, {0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110}},
    {'T', 5, {0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100}},
    {'U', 5, {0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110}},
    {'V', 5, {0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100}},
    {'W', 5, {0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b10101, 0b01010}},
    {'X', 5, {0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001}},
    {'Y', 5, {0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100}},
    {'Z', 5, {0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111}},
    {'d', 5, {0b00001, 0b00001, 0b01101, 0b10011, 0b10001, 0b10011, 0b01101}},
    {'h', 5, {0b10000, 0b10000, 0b10110, 0b11001, 0b10001, 0b10001, 0b10001}},
    {'k', 5, {0b10000, 0b10000, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010}},
    {'s', 5, {0b00000, 0b00000, 0b01111, 0b10000, 0b01110, 0b00001, 0b11110}},
    {'%', 5, {0b11001, 0b11010, 0b00010, 0b00100, 0b01000, 0b01011, 0b10011}},
    {':', 1, {0b0, 0b0, 0b1, 0b0, 0b1, 0b0, 0b0}},
    {'.', 1, {0b0, 0b0, 0b0, 0b0, 0b0, 0b0, 0b1}},
    {',', 1, {0b0, 0b0, 0b0, 0b0, 0b0, 0b1, 0b1}},
    {'\'', 1, {0b1, 0b1, 0b0, 0b0, 0b0, 0b0, 0b0}},
    {'!', 1, {0b1, 0b1, 0b1, 0b1, 0b1, 0b0, 0b1}},
    {'?', 5, {0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b00000, 0b00100}},
    {'-', 3, {0b000, 0b000, 0b000, 0b111, 0b000, 0b000, 0b000}},
    {'+', 3, {0b000, 0b010, 0b010, 0b111, 0b010, 0b010, 0b000}},
    {'/', 3, {0b001, 0b001, 0b010, 0b010, 0b010, 0b100, 0b100}},
    {' ', 2, {0b0, 0b0, 0b0, 0b0, 0b0, 0b0, 0b0}},
};

const DotGlyph *dotGlyph(char c) {
  for (const DotGlyph &g : dotGlyphs)
    if (g.c == c) return &g;
  if (c >= 'a' && c <= 'z') return dotGlyph(c - 32); // no dedicated lowercase -> caps
  return nullptr;
}

// Advance from one glyph origin to the next (glyph width + one grid gap).
int dotCharAdv(char c, int pitch, int r) {
  const DotGlyph *g = dotGlyph(c);
  int w = g ? g->w : 3; // unknown chars advance like a 3-col blank
  return (w - 1) * pitch + 2 * r + 1 + pitch;
}

int dotTextWidth(const String &s, int pitch, int r) {
  if (s.length() == 0) return 0;
  int w = 0;
  for (unsigned int i = 0; i < s.length(); i++) w += dotCharAdv(s[i], pitch, r);
  return w - pitch; // no gap after the last glyph
}

int dotTextHeight(int pitch, int r) { return 6 * pitch + 2 * r + 1; }

// One glyph, (x, y) = top-left edge. r = dot radius (0 = single pixel).
void drawDotChar(char c, int x, int y, int pitch, int r, uint16_t color) {
  const DotGlyph *g = dotGlyph(c);
  if (!g) return;
  for (int ry = 0; ry < 7; ry++)
    for (int cx = 0; cx < g->w; cx++)
      if (g->rows[ry] & (1 << (g->w - 1 - cx))) {
        if (r <= 0) tft.drawPixel(x + r + cx * pitch, y + r + ry * pitch, color);
        else tft.fillCircle(x + r + cx * pitch, y + r + ry * pitch, r, color);
      }
}

void drawDotText(const String &s, int x, int y, int pitch, int r, uint16_t color) {
  for (unsigned int i = 0; i < s.length(); i++) {
    drawDotChar(s[i], x, y, pitch, r, color);
    x += dotCharAdv(s[i], pitch, r);
  }
}

void drawDotTextC(const String &s, int cx, int y, int pitch, int r, uint16_t color) {
  drawDotText(s, cx - dotTextWidth(s, pitch, r) / 2, y, pitch, r, color);
}

void drawDotTextR(const String &s, int xRight, int y, int pitch, int r, uint16_t color) {
  drawDotText(s, xRight - dotTextWidth(s, pitch, r), y, pitch, r, color);
}

String dotFitText(String s, int maxPx, int pitch, int r) {
  if (dotTextWidth(s, pitch, r) <= maxPx) return s;
  while (s.length() > 0 && dotTextWidth(s + "..", pitch, r) > maxPx) s.remove(s.length() - 1);
  return s + "..";
}

// Square-dot variant on the same 5x7 glyphs: d x d filled squares. With
// d == pitch the strokes fuse solid - bold mini caps to pair with the dotted
// numerals (Nothing does the same: dotted digits, solid small labels).
int sqCharAdv(char c, int pitch, int d) {
  const DotGlyph *g = dotGlyph(c);
  int w = g ? g->w : 3;
  return (w - 1) * pitch + d + pitch;
}

int sqTextWidth(const String &s, int pitch, int d) {
  if (s.length() == 0) return 0;
  int w = 0;
  for (unsigned int i = 0; i < s.length(); i++) w += sqCharAdv(s[i], pitch, d);
  return w - pitch;
}

void drawSqText(const String &s, int x, int y, int pitch, int d, uint16_t color) {
  for (unsigned int i = 0; i < s.length(); i++) {
    const DotGlyph *g = dotGlyph(s[i]);
    if (g)
      for (int ry = 0; ry < 7; ry++)
        for (int cx = 0; cx < g->w; cx++)
          if (g->rows[ry] & (1 << (g->w - 1 - cx)))
            tft.fillRect(x + cx * pitch, y + ry * pitch, d, d, color);
    x += sqCharAdv(s[i], pitch, d);
  }
}

void drawSqTextC(const String &s, int cx, int y, int pitch, int d, uint16_t color) {
  drawSqText(s, cx - sqTextWidth(s, pitch, d) / 2, y, pitch, d, color);
}

// Tiny-bold 3x5 caps (2x2 square dots): denser than the 5x7 face at the
// same height, used where a label must stay narrow but readable.
struct TinyGlyph {
  char c;
  uint8_t rows[5];
};

const TinyGlyph tinyGlyphs[] = {
    {'R', {0b110, 0b101, 0b110, 0b101, 0b101}},
    {'E', {0b111, 0b100, 0b110, 0b100, 0b111}},
    {'S', {0b011, 0b100, 0b010, 0b001, 0b110}},
    {'T', {0b111, 0b010, 0b010, 0b010, 0b010}},
};

void drawTinyBoldText(const String &s, int cx, int y, uint16_t color) {
  const int P = 2, D = 2;                                  // grid pitch / square dot size
  int x = cx - ((int)s.length() * (2 * P + D) + ((int)s.length() - 1) * 2) / 2;
  for (unsigned int i = 0; i < s.length(); i++) {
    for (const TinyGlyph &g : tinyGlyphs)
      if (g.c == s[i]) {
        for (int ry = 0; ry < 5; ry++)
          for (int gx = 0; gx < 3; gx++)
            if (g.rows[ry] & (0b100 >> gx)) tft.fillRect(x + gx * P, y + ry * P, D, D, color);
        break;
      }
    x += 2 * P + D + 2;
  }
}

void drawAttentionPrompt(AttentionKind kind) {
  lastQuota5h = "";
  lastQuotaWk = "";
  const int inner = ALERT_OUTER_THICK + ALERT_INNER_THICK;
  tft.fillRect(inner, QUOTA_LABEL_Y - 1, SCREEN_W - 2 * inner,
               QUOTA_VALUE_Y + 23 - (QUOTA_LABEL_Y - 1), TFT_BLACK);
  if (kind == ATTN_QUESTION) {
    drawSqTextC("ASKING YOU", 120, QUOTA_LABEL_Y, 2, 2, TFT_WHITE);
    drawDotTextC("QUESTION?", 120, QUOTA_VALUE_Y, 3, 1, TFT_CYAN);
  } else {
    drawSqTextC("ACT NOW", 120, QUOTA_LABEL_Y, 2, 2, TFT_WHITE);
    drawDotTextC("APPROVE!", 120, QUOTA_VALUE_Y, 3, 1, TFT_YELLOW);
  }
}

void drawQuotaText(float hourPct, float weekPct, bool force, const char *singleLabel = "Wk", bool forceSingle = false) {
  // Codex dropped the 5h window (2026-07): the bridge then sends
  // primary_pct=null, so collapse to a single centered column.
  // Grok has one credit window too; singleLabel is "Wk" or "Mo".
  bool single = forceSingle || (hourPct < 0 && weekPct >= 0);
  static int8_t lastSingle = -1;
  static const char *lastLabel = "Wk";
  if (single && singleLabel != lastLabel) {
    lastLabel = singleLabel;
    lastSingle = -1;
  }
  if ((int8_t)single != lastSingle) {
    lastSingle = (int8_t)single;
    force = true;
    // Stay inside the ring. A full-width clear here used to punch a gap out of
    // both vertical bars (Codex, and Grok, are the single-column case).
    const int ringInner = RING_MARGIN + RING_THICKNESS;
    tft.fillRect(ringInner, QUOTA_LABEL_Y, SCREEN_W - 2 * ringInner,
                 QUOTA_VALUE_Y + 22 - QUOTA_LABEL_Y, TFT_BLACK);
  }
  if (single) {
    if (force) drawSqTextC(singleLabel, 120, QUOTA_LABEL_Y, 2, 2, TFT_LIGHTGREY);
    String v = pctText(weekPct);
    if (force || v != lastQuotaWk) {
      lastQuotaWk = v;
      lastQuota5h = "";
      tft.fillRect(120 - 50, QUOTA_VALUE_Y, 100, 22, TFT_BLACK);
      drawDotTextC(v, 120, QUOTA_VALUE_Y, 3, 1, TFT_WHITE);
    }
    return;
  }
  if (force) {
    drawSqTextC("5h", QUOTA_COL1_X, QUOTA_LABEL_Y, 2, 2, TFT_LIGHTGREY);
    drawSqTextC("Wk", QUOTA_COL2_X, QUOTA_LABEL_Y, 2, 2, TFT_LIGHTGREY);
  }
  String v1 = pctText(hourPct), v2 = pctText(weekPct);
  if (force || v1 != lastQuota5h) {
    lastQuota5h = v1;
    tft.fillRect(QUOTA_COL1_X - 50, QUOTA_VALUE_Y, 100, 22, TFT_BLACK);
    drawDotTextC(v1, QUOTA_COL1_X, QUOTA_VALUE_Y, 3, 1, TFT_WHITE);
  }
  if (force || v2 != lastQuotaWk) {
    lastQuotaWk = v2;
    tft.fillRect(QUOTA_COL2_X - 50, QUOTA_VALUE_Y, 100, 22, TFT_BLACK);
    drawDotTextC(v2, QUOTA_COL2_X, QUOTA_VALUE_Y, 3, 1, TFT_WHITE);
  }
}

// ---------- quota-exhausted countdown ----------
// When the current app's 5h or weekly window is used up, the pet is replaced
// by a countdown to that window's reset (bridge sends minutes-until-reset).
// A spent weekly window blocks usage even after the 5h one resets, so the
// weekly countdown takes priority when both are exhausted.

enum CdType { CD_NONE, CD_5H, CD_WEEK };

float currentHourPct() {
  if (currentApp == APP_CODEX) return codexStatus.primaryPct;
  if (currentApp == APP_GEMINI) return geminiStatus.primaryPct;
  return claudeStatus.fiveHourPct;
}

int currentHourResetMin() {
  if (currentApp == APP_CODEX) return codexStatus.primaryResetMin;
  if (currentApp == APP_GEMINI) return geminiStatus.primaryResetMin;
  return claudeStatus.fiveHourResetMin;
}

float currentWeekPct() {
  if (currentApp == APP_CODEX) return codexStatus.weeklyPct;
  if (currentApp == APP_GEMINI) return geminiStatus.weeklyPct;
  return claudeStatus.sevenDayPct;
}

int currentWeekResetMin() {
  if (currentApp == APP_CODEX) return codexStatus.weeklyResetMin;
  if (currentApp == APP_GEMINI) return geminiStatus.weeklyResetMin;
  return claudeStatus.sevenDayResetMin;
}

CdType desiredCountdown() {
  if (currentAppAttention() != ATTN_NONE) return CD_NONE;
  if (currentWeekPct() >= 99.9f && currentWeekResetMin() >= 0) return CD_WEEK;
  if (currentHourPct() >= 99.9f && currentHourResetMin() >= 0) return CD_5H;
  return CD_NONE;
}

CdType showingCd = CD_NONE; // what's on screen now (vs desiredCountdown())
String lastCountdown;

// The bridge only reports whole minutes, so the seconds tick locally against
// a deadline anchored at millis(). Re-anchor only when the bridge disagrees
// by more than ~a minute (new window, big clock drift), otherwise a poll
// landing mid-minute would make the seconds jump around.
unsigned long cdDeadlineMs = 0; // 0 = not anchored
ActiveApp cdApp = APP_CLAUDE;   // which app/window the anchor belongs to
CdType cdAnchorType = CD_NONE;

void syncCountdownDeadline() {
  int m = showingCd == CD_WEEK ? currentWeekResetMin() : currentHourResetMin();
  if (m < 0) {
    cdDeadlineMs = 0;
    return;
  }
  long bridgeSec = (long)m * 60 + 30; // bridge floors to minutes: assume mid-minute
  long ourSec = (long)(cdDeadlineMs - millis()) / 1000;
  if (cdDeadlineMs == 0 || cdApp != currentApp || cdAnchorType != showingCd || ourSec < 0 ||
      labs(ourSec - bridgeSec) > 90) {
    cdDeadlineMs = millis() + (unsigned long)bridgeSec * 1000UL;
    cdApp = currentApp;
    cdAnchorType = showingCd;
  }
}

void drawCountdown(bool force) {
  long remain = cdDeadlineMs ? (long)(cdDeadlineMs - millis()) / 1000
                             : (long)(showingCd == CD_WEEK ? currentWeekResetMin() : currentHourResetMin()) * 60;
  if (remain < 0) remain = 0;
  char buf[16];
  long hours = remain / 3600;
  if (hours >= 100) // weekly can be up to 168h: h:mm:ss wouldn't fit the ring
    snprintf(buf, sizeof(buf), "%ld:%02ld", hours, (remain % 3600) / 60);
  else
    snprintf(buf, sizeof(buf), "%ld:%02ld:%02ld", hours, (remain % 3600) / 60, remain % 60);
  String t(buf);
  if (!force && t == lastCountdown) return;
  // A length change ("100:00" -> "99:59:59") shifts every glyph cell, so the
  // whole region must clear; otherwise same-length digits line up 1:1.
  if (t.length() != lastCountdown.length()) force = true;
  const int P = 6, R = 2, VAL_Y = 100; // countdown dot metrics
  int x = SCREEN_CX - dotTextWidth(t, P, R) / 2;
  if (force) {
    tft.fillRect(SCREEN_CX - 99, 66, 198, 84, TFT_BLACK);
    const char *cdLabel = "5h RESET IN";
    if (showingCd == CD_WEEK)
      cdLabel = (currentApp == APP_CLAUDE && claudeStatus.periodMonthly) ? "Mo RESET IN" : "Wk RESET IN";
    drawDotTextC(cdLabel, SCREEN_CX, 72, 2, 0, TFT_LIGHTGREY);
    drawDotText(t, x, VAL_Y, P, R, TFT_ORANGE);
  } else {
    // Same length = identical cell layout: repaint only the digits that
    // changed, so the once-a-second tick never flashes the whole row.
    for (unsigned int i = 0; i < t.length(); i++) {
      int adv = dotCharAdv(t[i], P, R);
      if (t[i] != lastCountdown[i]) {
        tft.fillRect(x, VAL_Y, adv - P, dotTextHeight(P, R), TFT_BLACK);
        drawDotChar(t[i], x, VAL_Y, P, R, TFT_ORANGE);
      }
      x += adv;
    }
  }
  lastCountdown = t;
}

// App logo in the top-left corner (inside the quota ring) so a glance tells
// which app the screen is currently showing. Drawn row-by-row from PROGMEM
// through rowBuf, same as the sprite path. (A dotted-logo experiment got
// reverted: at 40px the sampled dots were unrecognizable.)
const int LOGO_X = 14, LOGO_Y = 18;

void drawAppLogo() {
  if (currentApp == APP_CLAUDE) {
    // Pitch 5 dots, about the old 40px logo. The box stays inside the ring
    // (inner edge is 14) and above the sprite (top around y=60).
    tft.fillRect(16, 16, 128, 42, TFT_BLACK);
    drawDotText("GROK", 18, 20, 5, 1, TFT_WHITE);
    return;
  }
  const uint16_t *logo = currentApp == APP_GEMINI ? gemini_logo_0 : codex_logo_0;
  int w = currentApp == APP_GEMINI ? GEMINI_LOGO_W : CODEX_LOGO_W;
  int h = currentApp == APP_GEMINI ? GEMINI_LOGO_H : CODEX_LOGO_H;
  for (int r = 0; r < h; r++) {
    memcpy_P(rowBuf, logo + (size_t)r * w, (size_t)w * 2);
    tft.pushImage(LOGO_X, LOGO_Y + r, w, 1, rowBuf);
  }
}

// Days until the weekly window resets, top-right corner inside the ring
// (mirrors the app logo top-left). Weekly only - the 5h window is too short
// for a day count to say anything. Under a day it degrades to hours.
// The x extent (166..225) stays clear of both the ring (>=226) and the
// sprite (x<=180 but only from y=60 down); the value must end above y=60.
const int RESET_CX = 198, RESET_LABEL_Y = 18, RESET_VALUE_Y = 33;
String lastResetDays;

String resetDaysText(int min) {
  if (min < 0) return "";
  if (min < 1440) return String((min + 59) / 60) + "h";
  return String((min + 1439) / 1440) + "d";
}

void drawResetDays(bool force) {
  String t = resetDaysText(currentWeekResetMin());
  if (!force && t == lastResetDays) return;
  lastResetDays = t;
  tft.fillRect(RESET_CX - 32, RESET_LABEL_Y, 60, RESET_VALUE_Y + 27 - RESET_LABEL_Y, TFT_BLACK);
  if (t.length() == 0) return;
  drawTinyBoldText("RESET", RESET_CX, RESET_LABEL_Y, TFT_LIGHTGREY);
  // 2 chars ("3d") get big 3px dots; 3 chars ("18h") drop a size to fit.
  int pitch = t.length() <= 2 ? 4 : 3;
  drawDotTextC(t, RESET_CX, RESET_VALUE_Y, pitch, 1, TFT_WHITE);
}

// Codex's ring percentage: the 5h window when it exists, otherwise the
// weekly one (Codex removed the 5h limit in 2026-07).
float codexRingPct() {
  if (codexStatus.primaryPct >= 0) return codexStatus.primaryPct;
  return max(codexStatus.weeklyPct, 0.0f);
}

float geminiRingPct() {
  if (geminiStatus.primaryPct >= 0) return geminiStatus.primaryPct;
  return max(geminiStatus.weeklyPct, 0.0f);
}

// Grok's ring percentage: the included-credit window when the bridge has it
// (carried in sevenDayPct; fiveHourPct stays empty), otherwise elapsed
// session time as a rough stand-in.
float claudeRingPct() {
  if (claudeStatus.fiveHourPct >= 0) return claudeStatus.fiveHourPct;
  if (claudeStatus.sevenDayPct >= 0) return claudeStatus.sevenDayPct;
  return claudeStatus.sessionWindowMin > 0
             ? (100.0 * claudeStatus.sessionMin / claudeStatus.sessionWindowMin)
             : 0;
}

const char *grokQuotaLabel() { return claudeStatus.periodMonthly ? "Mo" : "Wk"; }

AttentionKind lastDrawnAttention = ATTN_NONE;

// Redraws whichever app is currently active, full screen: quota ring +
// sprite (or the reset countdown while the 5h window is exhausted).
// Full clear + repaint - only for real transitions (app switch, mode return,
// sprite change, attention enter/exit); steady-state updates go through refreshActiveApp().
void drawActiveApp() {
  tft.fillScreen(TFT_BLACK);
  ringLastPct = -1000; // screen was cleared: force the ring repaint
  lastDrawnAttention = currentAppAttention();
  showingCd = desiredCountdown();
  if (showingCd != CD_NONE) syncCountdownDeadline();
  else cdDeadlineMs = 0;

  if (lastDrawnAttention != ATTN_NONE) {
    drawAlertBorder(lastDrawnAttention, flashOn);
    if (currentApp == APP_CLAUDE) drawClaudeSprite(claudeFrame);
    else if (currentApp == APP_GEMINI) drawGeminiSprite(geminiFrame);
    else drawCodexSprite(codexFrame);
    drawAttentionPrompt(lastDrawnAttention);
  } else if (currentApp == APP_CLAUDE) {
    drawSquareRing(claudeRingPct(), currentStatusColor());
    if (showingCd == CD_NONE) drawClaudeSprite(claudeFrame);
    drawQuotaText(claudeStatus.fiveHourPct, claudeStatus.sevenDayPct, true, grokQuotaLabel(), claudeStatus.fiveHourPct < 0);
  } else if (currentApp == APP_GEMINI) {
    drawSquareRing(geminiRingPct(), currentStatusColor());
    if (showingCd == CD_NONE) drawGeminiSprite(geminiFrame);
    drawQuotaText(geminiStatus.primaryPct, geminiStatus.weeklyPct, true);
  } else {
    drawSquareRing(codexRingPct(), currentStatusColor());
    if (showingCd == CD_NONE) drawCodexSprite(codexFrame);
    drawQuotaText(codexStatus.primaryPct, codexStatus.weeklyPct, true);
  }
  if (showingCd != CD_NONE) drawCountdown(true);
  drawAppLogo();
  drawResetDays(true);
}

// In-place refresh after a bridge poll: ring repaint + only the text that
// actually changed. No fillScreen, so the 5s poll doesn't blank the screen.
void refreshActiveApp() {
  if (currentAppAttention() != lastDrawnAttention || desiredCountdown() != showingCd) {
    drawActiveApp();
    return;
  }
  if (lastDrawnAttention != ATTN_NONE) {
    drawResetDays(false);
    return;
  }
  if (currentApp == APP_CLAUDE) {
    drawSquareRing(claudeRingPct(), currentStatusColor());
    drawQuotaText(claudeStatus.fiveHourPct, claudeStatus.sevenDayPct, false, grokQuotaLabel(), claudeStatus.fiveHourPct < 0);
  } else if (currentApp == APP_GEMINI) {
    drawSquareRing(geminiRingPct(), currentStatusColor());
    drawQuotaText(geminiStatus.primaryPct, geminiStatus.weeklyPct, false);
  } else {
    drawSquareRing(codexRingPct(), currentStatusColor());
    drawQuotaText(codexStatus.primaryPct, codexStatus.weeklyPct, false);
  }
  drawResetDays(false);
  if (showingCd != CD_NONE) {
    syncCountdownDeadline();
    drawCountdown(false);
  }
}

// Redraws just the ring (cheap) - used for status color animation ticks
// between full redraws.
void redrawRingOnly() {
  if (currentApp == APP_CLAUDE) drawSquareRing(claudeRingPct(), currentStatusColor());
  else if (currentApp == APP_GEMINI) drawSquareRing(geminiRingPct(), currentStatusColor());
  else drawSquareRing(codexRingPct(), currentStatusColor());
}

// Debounced working flag: `raw` has to hold its new value for
// WORK_DEBOUNCE_MS before the filter reports it, so one stale or blipped poll
// cannot reassign the screen. The first call seeds the filter, so whatever is
// already running at boot shows immediately.
struct WorkFilter {
  bool stable = false;
  bool pending = false;
  bool primed = false;
  unsigned long changedMs = 0;
};
WorkFilter claudeWork, codexWork, geminiWork;

bool debouncedWorking(WorkFilter &f, bool raw, unsigned long now) {
  if (!f.primed) {
    f.primed = true;
    f.stable = raw;
    f.pending = raw;
    f.changedMs = now;
    return f.stable;
  }
  if (raw != f.pending) {
    f.pending = raw;
    f.changedMs = now;
  }
  if (raw != f.stable && now - f.changedMs >= WORK_DEBOUNCE_MS) {
    f.stable = raw;
  }
  return f.stable;
}

// Who gets the screen:
//   - any approval/question prompt   -> highest priority (approval > question),
//                                       preempts pinned modes & rotates ties
//   - display mode pinned            -> that app, always
//   - exactly one app working        -> that app, once the status has settled
//   - several working                -> keep the current app while it is one of them
//   - none working                   -> rotate slowly; in auto mode the cycle is
//                                       Grok -> Codex -> Gemini -> UP
// Working/idle runs through WORK_DEBOUNCE_MS and every switch starts a
// MIN_HOLD_MS floor, so a flapping status cannot strobe the screen.
bool updateActiveApp() {
  ActiveApp desired = currentApp;
  unsigned long now = millis();
  // Always step the filters, even on the branches that ignore their result,
  // so a pinned or needs-input stretch does not leave them stale.
  bool claudeWorking = debouncedWorking(claudeWork, claudeStatus.status == "working", now);
  bool codexWorking = debouncedWorking(codexWork, codexStatus.status == "working", now);
  bool geminiWorking = debouncedWorking(geminiWork, geminiStatus.status == "working", now);
  bool working[3] = {claudeWorking, codexWorking, geminiWorking};
  AttentionKind attn[3] = {claudeStatus.attention, codexStatus.attention, geminiStatus.attention};
  ActiveApp apps[3] = {APP_CLAUDE, APP_CODEX, APP_GEMINI};
  int workCount = (claudeWorking ? 1 : 0) + (codexWorking ? 1 : 0) + (geminiWorking ? 1 : 0);

  AttentionKind topAttn = ATTN_NONE;
  for (int i = 0; i < 3; i++) {
    if (attn[i] == ATTN_APPROVAL) { topAttn = ATTN_APPROVAL; break; }
    if (attn[i] == ATTN_QUESTION) topAttn = ATTN_QUESTION;
  }

  if (topAttn != ATTN_NONE) {
    upTurn = false;
    int topCount = 0;
    for (int i = 0; i < 3; i++)
      if (attn[i] == topAttn) topCount++;
    if (topCount == 1) {
      for (int i = 0; i < 3; i++)
        if (attn[i] == topAttn) { desired = apps[i]; break; }
    } else if (appAttention(currentApp) != topAttn) {
      for (int i = 0; i < 3; i++)
        if (attn[i] == topAttn) { desired = apps[i]; break; }
    } else if (now - lastSwitchMs >= ALERT_ROTATE_MS) {
      int curIdx = currentApp == APP_CODEX ? 1 : currentApp == APP_GEMINI ? 2 : 0;
      for (int step = 1; step <= 3; step++) {
        int idx = (curIdx + step) % 3;
        if (attn[idx] == topAttn) { desired = apps[idx]; break; }
      }
    }
  } else if (displayMode == MODE_CLAUDE) {
    desired = APP_CLAUDE;
    upTurn = false;
  } else if (displayMode == MODE_CODEX) {
    desired = APP_CODEX;
    upTurn = false;
  } else if (displayMode == MODE_GEMINI) {
    desired = APP_GEMINI;
    upTurn = false;
  } else if (now - lastSwitchMs < MIN_HOLD_MS) {
    return false; // just switched - let the current app hold the screen
  } else if (workCount == 1) {
    upTurn = false;
    for (int i = 0; i < 3; i++)
      if (working[i]) desired = apps[i];
  } else if (workCount > 1) {
    upTurn = false;
    bool currentWorking = (currentApp == APP_CLAUDE && claudeWorking) ||
                          (currentApp == APP_CODEX && codexWorking) ||
                          (currentApp == APP_GEMINI && geminiWorking);
    if (!currentWorking) {
      for (int i = 0; i < 3; i++)
        if (working[i]) { desired = apps[i]; break; }
    }
  } else if (now - lastSwitchMs >= (upTurn ? UP_IDLE_MS : SWITCH_IDLE_MS)) {
    lastSwitchMs = now;
    bool upAllowed = displayMode == MODE_AUTO;
    if (upTurn) {
      upTurn = false;
      desired = APP_CLAUDE;
    } else if (currentApp == APP_CLAUDE) {
      desired = APP_CODEX;
    } else if (currentApp == APP_CODEX) {
      desired = APP_GEMINI;
    } else if (upAllowed) {
      upTurn = true; // Gemini -> UP; currentApp stays, effectiveMode() switches
    } else {
      desired = APP_CLAUDE;
    }
  }

  if (desired != currentApp) {
    currentApp = desired;
    lastSwitchMs = now;
    return true;
  }
  return false;
}

// ---------- stock watchlist screen ----------

bool handleStockPayload(const String &payload) {
  JsonDocument doc;
  if (deserializeJson(doc, payload)) return false;
  JsonArray arr = doc["stocks"];
  stockCount = 0;
  for (JsonObject s : arr) {
    if (stockCount >= MAX_STOCKS) break;
    stocks[stockCount].code = s["code"] | "";
    stocks[stockCount].price = s["price"] | "";
    stocks[stockCount].pct = s["pct"] | "";
    stocks[stockCount].up = s["up"] | 0;
    stockCount++;
  }
  stockNamesRev = doc["names_rev"] | -1;
  stockEverLoaded = true;
  stockDirty = true;
  return true;
}

// Streams bridge-rendered name strips over HTTP and blits one per row (top
// line, right of the ASCII code). USB mode receives the same rows over serial.
bool drawStockNames() {
  if (WiFi.status() != WL_CONNECTED || bridgeHost.length() == 0) return false;
  WiFiClient client;
  HTTPClient http;
  String url = "http://" + bridgeHost + "/stock/names.raw";
  http.setTimeout(BRIDGE_HTTP_TIMEOUT_MS);
  if (!http.begin(client, url)) return false;
  int code = http.GET();
  if (code != HTTP_CODE_OK) {
    http.end();
    return false;
  }
  WiFiClient *stream = http.getStreamPtr();
  uint8_t cnt = 0;
  if (stream->readBytes(&cnt, 1) != 1) {
    http.end();
    return false;
  }
  const size_t rowBytes = (size_t)STOCK_NAME_W * 2;
  bool ok = true;
  for (int i = 0; i < cnt && ok; i++) {
    int y0 = 10 + i * 54;
    for (int r = 0; r < STOCK_NAME_H; r++) {
      if (stream->readBytes((uint8_t *)rowBuf, rowBytes) != (int)rowBytes) {
        ok = false;
        break;
      }
      if (i < stockCount) tft.pushImage(70, y0 + r, STOCK_NAME_W, 1, rowBuf);
      yield();
    }
  }
  http.end();
  return ok;
}

void pollStock() {
  if (WiFi.status() != WL_CONNECTED || bridgeHost.length() == 0) return;
  WiFiClient client;
  HTTPClient http;
  String url = "http://" + bridgeHost + "/stock";
  http.setTimeout(BRIDGE_HTTP_TIMEOUT_MS);
  if (!http.begin(client, url)) return;
  int code = http.GET();
  if (code == HTTP_CODE_OK) handleStockPayload(http.getString());
  http.end();
}

// 54px per row: small grey code on top, big font-4 price (white) on the left
// and change% on the right - red rising / green falling (CN convention).
// Rows repaint only when their text changes, same trick as everywhere else.
void drawStockScreen() {
  if (!stockChromeDrawn) {
    tft.fillScreen(TFT_BLACK);
    stockChromeDrawn = true;
    for (int i = 0; i < MAX_STOCKS; i++) {
      stockLastCode[i] = "\x01"; // force repaint
      stockLastVal[i] = "\x01";
    }
    stockNamesDrawnRev = -1;
    tft.setTextDatum(TC_DATUM);
    tft.setTextColor(0x7BEF, TFT_BLACK);
    tft.drawString("STOCKS", SCREEN_CX, 228, 1);
  }
  stockDirty = false;

  if (stockCount == 0) {
    if (stockLastCode[0] != "") {
      for (int i = 0; i < MAX_STOCKS; i++) {
        stockLastCode[i] = "";
        stockLastVal[i] = "";
      }
      tft.fillRect(0, 0, SCREEN_W, 226, TFT_BLACK);
      tft.setTextDatum(TC_DATUM);
      tft.setTextColor(TFT_LIGHTGREY, TFT_BLACK);
      tft.drawString(stockEverLoaded ? "No stocks configured" : "Waiting for bridge...", SCREEN_CX, 100, 2);
      if (stockEverLoaded) tft.drawString("Mac menu: Set watchlist", SCREEN_CX, 124, 2);
    }
    return;
  }

  for (int i = 0; i < MAX_STOCKS; i++) {
    int y0 = 10 + i * 54;
    bool has = i < stockCount;
    // top line (code + name strip) and value line refresh independently, so
    // a price tick never wipes the name bitmap
    String codeKey = has ? stocks[i].code : "";
    if (codeKey != stockLastCode[i]) {
      stockLastCode[i] = codeKey;
      tft.fillRect(0, y0, SCREEN_W, 17, TFT_BLACK);
      stockNamesDrawnRev = -1; // strip area wiped: re-fetch names
      if (has) {
        tft.setTextDatum(TL_DATUM);
        tft.setTextColor(0x7BEF, TFT_BLACK);
        tft.drawString(stocks[i].code, 14, y0, 2);
      }
    }
    String valKey = has ? stocks[i].price + "|" + stocks[i].pct + "|" + String(stocks[i].up) : "";
    if (valKey != stockLastVal[i]) {
      stockLastVal[i] = valKey;
      tft.fillRect(0, y0 + 18, SCREEN_W, 36, TFT_BLACK); // value line + inter-row gap
      if (has) {
        tft.setTextDatum(TL_DATUM);
        tft.setTextColor(TFT_WHITE, TFT_BLACK);
        tft.drawString(stocks[i].price, 14, y0 + 18, 4);
        uint16_t pc = stocks[i].up > 0 ? TFT_RED : (stocks[i].up < 0 ? TFT_GREEN : TFT_LIGHTGREY);
        tft.setTextDatum(TR_DATUM);
        tft.setTextColor(pc, TFT_BLACK);
        tft.drawString(stocks[i].pct, 226, y0 + 18, 4);
      }
    }
  }

  // CJK name strips, re-fetched when the watchlist (names_rev) changes.
  if (stockNamesRev >= 0 && stockNamesDrawnRev != stockNamesRev) {
    // While USB is active, the bridge is already pushing quotes over serial.
    // A failed HTTP request can block loop() for 3s, overflowing the 2048B
    // UART buffer while name rows arrive and forcing the whole strip to retry.
    if (wiredActive()) requestNamesOverSerial(stockNamesRev);
    else if (drawStockNames()) stockNamesDrawnRev = stockNamesRev;
  }
}

// ---------- WiFi / bridge polling ----------

WiFiManager wifiManager; // global: the config portal now runs non-blocking in loop()

void configModeCallback(WiFiManager *wm) {
  tft.fillScreen(TFT_BLACK);
  tft.setTextDatum(TL_DATUM);
  tft.setTextColor(TFT_WHITE, TFT_BLACK);
  tft.drawString("WiFi setup needed", 8, 32, 2);
  tft.drawString("Connect phone to AP:", 8, 62, 2);
  tft.setTextColor(TFT_YELLOW, TFT_BLACK);
  tft.drawString(WIFI_PORTAL_AP_NAME, 8, 87, 2);
  tft.setTextColor(TFT_WHITE, TFT_BLACK);
  tft.drawString("then open 192.168.4.1", 8, 117, 2);
  tft.setTextColor(TFT_CYAN, TFT_BLACK);
  tft.drawString("Or: plug into the computer", 8, 155, 2);
  tft.drawString("via USB - no WiFi needed", 8, 178, 2);
  tft.setTextColor(TFT_DARKGREY, TFT_BLACK);
  tft.drawString("Firmware v" FW_VERSION, 8, 215, 2);
}

// Non-blocking: with saved credentials this still waits ~10s for the join,
// but a missing/failed WiFi no longer traps boot in the portal - the portal
// keeps running from loop() while the USB serial link can take over the
// screen (wired mode for APs with client isolation).
void setupWiFi() {
  wifiManager.setAPCallback(configModeCallback);
  wifiManager.setConfigPortalBlocking(false);

  tft.fillScreen(TFT_BLACK);
  tft.setTextDatum(TL_DATUM);
  tft.setTextColor(TFT_WHITE, TFT_BLACK);
  tft.drawString("Connecting WiFi...", 8, 100, 2);

  Serial.println("[wifi] starting WiFiManager autoConnect (non-blocking portal)...");
  bool ok = wifiManager.autoConnect(WIFI_PORTAL_AP_NAME);
  Serial.printf("[wifi] autoConnect result=%d ssid=%s ip=%s\n", ok, WiFi.SSID().c_str(),
                WiFi.localIP().toString().c_str());
  Serial.printf("[wifi] bridge host = '%s'\n", bridgeHost.c_str());
}

AttentionKind parseAttention(JsonObject obj) {
  bool ni = obj["needs_input"] | false;
  if (!ni) return ATTN_NONE;
  const char *att = obj["attention"] | "";
  if (strcmp(att, "question") == 0) return ATTN_QUESTION;
  return ATTN_APPROVAL;
}

AttentionKind prevAppAttn[3] = {ATTN_NONE, ATTN_NONE, ATTN_NONE};
bool wasAnyAlert = false;
ActiveApp savedAppBeforeAlert = APP_CLAUDE;
bool savedUpTurnBeforeAlert = false;

bool parseStatusJson(const String &payload) {
  JsonDocument doc;
  DeserializationError err = deserializeJson(doc, payload);
  if (err) return false;

  // The host already sends Unix seconds over both HTTP and USB. Anchor it to
  // millis() so market boundaries still change between 5-second status polls.
  long ts = doc["ts"] | 0L;
  if (ts >= 1577836800L) { // reject absent/invalid timestamps (before 2020)
    bridgeEpoch = (unsigned long)ts;
    bridgeEpochAtMs = millis();
    if (doc["cn_trading_day"].is<bool>()) {
      tradingDayFlag = doc["cn_trading_day"].as<bool>() ? 1 : 0;
      tradingDayIndex = ((unsigned long)ts + 8UL * 3600UL) / 86400UL;
    }
  }

  // Optional for backwards compatibility with older bridge clients. Unlike
  // brightness this is deliberately transient and is never written to flash.
  if (doc["screen_on"].is<bool>()) {
    setScreenPower(doc["screen_on"].as<bool>());
  }

  // "grok" is the current bridge. "claude" remains accepted so an older
  // bridge build still fills this slot until it is updated.
  JsonObject c = doc["grok"];
  if (c.isNull()) c = doc["claude"];
  if (!c.isNull()) {
    claudeStatus.status = c["status"] | "unknown";
    claudeStatus.tokensToday = c["tokens_today"] | 0;
    claudeStatus.sessionMin = c["session_min"] | 0;
    claudeStatus.sessionWindowMin = c["session_window_min"] | 300;
    claudeStatus.fiveHourPct = c["five_hour_pct"] | -1.0;
    claudeStatus.fiveHourResetMin = c["five_hour_reset_min"] | -1;
    claudeStatus.sevenDayPct = c["seven_day_pct"] | -1.0;
    claudeStatus.sevenDayResetMin = c["seven_day_reset_min"] | -1;
    claudeStatus.attention = parseAttention(c);
    claudeStatus.needsInput = claudeStatus.attention != ATTN_NONE;
    const char *period = c["period"] | "week";
    claudeStatus.periodMonthly = strcmp(period, "month") == 0;
  }

  JsonObject g = doc["gemini"];
  if (!g.isNull()) {
    geminiStatus.status = g["status"] | "unknown";
    geminiStatus.tokensToday = g["tokens_today"] | 0;
    geminiStatus.primaryPct = g["primary_pct"] | -1.0;
    geminiStatus.primaryResetMin = g["primary_reset_min"] | -1;
    geminiStatus.weeklyPct = g["weekly_pct"] | -1.0;
    geminiStatus.weeklyResetMin = g["weekly_reset_min"] | -1;
    geminiStatus.attention = parseAttention(g);
    geminiStatus.needsInput = geminiStatus.attention != ATTN_NONE;
  }

  JsonObject x = doc["codex"];
  if (!x.isNull()) {
    codexStatus.status = x["status"] | "unknown";
    codexStatus.tokensToday = x["tokens_today"] | 0;
    codexStatus.primaryPct = x["primary_pct"] | -1.0;
    codexStatus.primaryResetMin = x["primary_reset_min"] | -1;
    codexStatus.weeklyPct = x["weekly_pct"] | -1.0;
    codexStatus.weeklyResetMin = x["weekly_reset_min"] | -1;
    codexStatus.attention = parseAttention(x);
    codexStatus.needsInput = codexStatus.attention != ATTN_NONE;
  }

  // Seed WorkFilter immediately when an alert clears into "working" so
  // auto mode keeps the resumed assistant on screen instead of bouncing for 8s.
  unsigned long nowMs = millis();
  AttentionKind newAttn[3] = {claudeStatus.attention, codexStatus.attention, geminiStatus.attention};
  bool workingNow[3] = {claudeStatus.status == "working", codexStatus.status == "working", geminiStatus.status == "working"};
  WorkFilter *filters[3] = {&claudeWork, &codexWork, &geminiWork};
  ActiveApp apps[3] = {APP_CLAUDE, APP_CODEX, APP_GEMINI};
  for (int i = 0; i < 3; i++) {
    if (prevAppAttn[i] != ATTN_NONE && newAttn[i] == ATTN_NONE && workingNow[i]) {
      filters[i]->primed = true;
      filters[i]->stable = true;
      filters[i]->pending = true;
      filters[i]->changedMs = nowMs;
      if (displayMode == MODE_AUTO) {
        savedAppBeforeAlert = apps[i];
        savedUpTurnBeforeAlert = false;
      }
    }
    prevAppAttn[i] = newAttn[i];
  }

  bool nowAlert = anyAppNeedsInput();
  if (nowAlert && !wasAnyAlert) {
    savedAppBeforeAlert = currentApp;
    savedUpTurnBeforeAlert = upTurn;
    wasAnyAlert = true;
  } else if (!nowAlert && wasAnyAlert) {
    wasAnyAlert = false;
    currentApp = savedAppBeforeAlert;
    upTurn = savedUpTurnBeforeAlert;
    lastSwitchMs = nowMs;
  }
  setAttentionBoost(nowAlert);
  return true;
}

bool mainlandMarketOpen() {
  if (bridgeEpoch == 0) return false;
  unsigned long chinaSeconds = bridgeEpoch + (millis() - bridgeEpochAtMs) / 1000UL + 8UL * 3600UL;
  unsigned long days = chinaSeconds / 86400UL;
  if (tradingDayFlag >= 0 && days == tradingDayIndex) {
    if (tradingDayFlag == 0) return false; // weekend or exchange holiday
  } else {
    int weekday = (days + 4) % 7; // Unix epoch was Thursday; 0 = Sunday
    if (weekday == 0 || weekday == 6) return false;
  }
  int minute = (chinaSeconds % 86400UL) / 60UL;
  return (minute >= 9 * 60 + 30 && minute < 11 * 60 + 30) ||
         (minute >= 13 * 60 && minute < 15 * 60);
}

DisplayMode effectiveMode() {
  if (anyAppNeedsInput()) return MODE_AUTO;
  if (displayMode != MODE_AUTO) return displayMode;
  unsigned long now = millis();
  bool claudeWorking = debouncedWorking(claudeWork, claudeStatus.status == "working", now);
  bool codexWorking = debouncedWorking(codexWork, codexStatus.status == "working", now);
  bool geminiWorking = debouncedWorking(geminiWork, geminiStatus.status == "working", now);
  bool idle = !claudeWorking && !codexWorking && !geminiWorking &&
              !claudeStatus.needsInput && !codexStatus.needsInput && !geminiStatus.needsInput;
  // Trading hours: a working assistant keeps the screen; stocks show only
  // while every assistant is idle. Outside those hours, idle rotates through UP.
  if (idle && mainlandMarketOpen()) return MODE_STOCK;
  if (idle && upTurn) return MODE_UP;
  return MODE_AUTO;
}

void pollBridge() {
  if (WiFi.status() != WL_CONNECTED || bridgeHost.length() == 0) {
    Serial.printf("[bridge] skip poll: wifi=%d host='%s'\n", WiFi.status() == WL_CONNECTED, bridgeHost.c_str());
    return;
  }

  WiFiClient client;
  HTTPClient http;
  String url = "http://" + bridgeHost + BRIDGE_DEFAULT_PATH;
  http.setTimeout(BRIDGE_HTTP_TIMEOUT_MS);

  if (!http.begin(client, url)) {
    Serial.println("[bridge] http.begin() failed");
    return;
  }
  int code = http.GET();
  Serial.printf("[bridge] GET %s -> %d\n", url.c_str(), code);
  if (code == HTTP_CODE_OK) {
    String payload = http.getString();
    if (parseStatusJson(payload)) {
      lastSuccessMs = millis();
      everPolled = true;
      Serial.printf("[bridge] claude=%s tok=%ld | codex=%s tok=%ld primary=%.0f%%\n",
                    claudeStatus.status.c_str(), claudeStatus.tokensToday,
                    codexStatus.status.c_str(), codexStatus.tokensToday, codexStatus.primaryPct);
    } else {
      Serial.println("[bridge] JSON parse failed");
    }
  } else {
    claudeStatus.status = "offline";
    codexStatus.status = "offline";
  }
  http.end();
  DisplayMode eff = effectiveMode();
  if (eff != MODE_STOCK && eff != MODE_UP && eff == lastEffectiveMode) {
    // Only a real app switch clears the screen; a plain data refresh paints
    // in place so the poll doesn't flash the whole display.
    if (updateActiveApp()) drawActiveApp();
    else refreshActiveApp();
  }
}

// ---------- wired (USB serial) bridge link ----------
// Fallback for WiFi networks with client isolation (device can't reach the
// bridge over LAN) - or for skipping WiFi setup entirely: when the clock is
// plugged into the computer over USB, the bridge pushes the same /status and
// /stock payloads down the CH340 serial line as newline-terminated frames:
//   bridge -> device:  #HELLO   #STATUS {json}   #STOCK {json}   #UP {json}   #CMD {json}
//                      #NAMES <rev> <count>   #NAMEROW <rev> <strip> <row> <b64>
//   device -> bridge:  #DEVICE {"name":"aiclock","fw":"x.y.z"}   #WANTNAMES <rev>
// Everything else the device prints (logs) is ignored by the bridge.
unsigned long lastSerialFrameMs = 0;
bool wiredEverLinked = false;
char serialLine[1600]; // biggest frame is #STATUS at ~600 bytes
size_t serialLineLen = 0;

bool wiredActive() { return wiredEverLinked && (millis() - lastSerialFrameMs) < 15000UL; }

const char *displayModeName(DisplayMode m);

void fillDeviceInfo(JsonDocument &doc) {
  doc["name"] = "aiclock";
  doc["ip"] = WiFi.localIP().toString();
  doc["ssid"] = WiFi.SSID();
  doc["bridge"] = bridgeHost;
  doc["mode"] = displayModeName(displayMode);
  doc["effective"] = displayModeName(effectiveMode());
  doc["showing"] = currentApp == APP_CODEX ? "codex" : currentApp == APP_GEMINI ? "gemini" : "claude";
  AttentionKind ca = currentAppAttention();
  doc["attention"] = ca == ATTN_APPROVAL ? "approval" : ca == ATTN_QUESTION ? "question" : "";
  doc["last_update_s"] = everPolled ? (long)((millis() - lastSuccessMs) / 1000) : -1;
  doc["sprite_rev"] = spriteRev;
  doc["brightness"] = brightness;
  doc["screen_on"] = screenPowerOn;
  doc["wired"] = wiredActive();
  doc["fw"] = FW_VERSION;
  JsonObject c = doc["claude"].to<JsonObject>();
  c["status"] = claudeStatus.status;
  c["custom_sprite"] = claudeCustom;
  c["w"] = CLAUDE_SPRITE_W;
  c["h"] = CLAUDE_SPRITE_H;
  JsonObject x = doc["codex"].to<JsonObject>();
  x["status"] = codexStatus.status;
  x["custom_sprite"] = codexCustom;
  x["w"] = CODEX_SPRITE_W;
  x["h"] = CODEX_SPRITE_H;
  JsonObject g = doc["gemini"].to<JsonObject>();
  g["status"] = geminiStatus.status;
  g["custom_sprite"] = geminiCustom;
  g["w"] = GEMINI_SPRITE_W;
  g["h"] = GEMINI_SPRITE_H;
}

// First data over either transport replaces the boot/portal screen.
void showMainUiIfNeeded() {
  if (mainUiShown) return;
  mainUiShown = true;
  drawStaticChrome();
  DisplayMode eff = effectiveMode();
  if (eff != MODE_STOCK && eff != MODE_UP) {
    updateActiveApp();
    drawActiveApp();
  }
}

// Minimal base64 decoder. Returns bytes written, or 0 if the input is
// malformed or would overrun - a partially decoded row would paint garbage
// pixels, so callers treat 0 as "drop this frame".
size_t base64Decode(const char *src, uint8_t *out, size_t outMax) {
  uint32_t acc = 0;
  int bits = 0;
  size_t n = 0;
  for (const char *p = src; *p && *p != '\r' && *p != '\n'; p++) {
    if (*p == '=' || *p == ' ') break;
    int v;
    if (*p >= 'A' && *p <= 'Z') v = *p - 'A';
    else if (*p >= 'a' && *p <= 'z') v = *p - 'a' + 26;
    else if (*p >= '0' && *p <= '9') v = *p - '0' + 52;
    else if (*p == '+') v = 62;
    else if (*p == '/') v = 63;
    else return 0;
    acc = (acc << 6) | (uint32_t)v;
    bits += 6;
    if (bits >= 8) {
      bits -= 8;
      if (n >= outMax) return 0;
      out[n++] = (uint8_t)((acc >> bits) & 0xFF);
    }
  }
  return n;
}

#include "up_screen.h"

// Rate-limited: drawStockScreen() runs on every repaint, and the transfer takes
// a few seconds, so without this the device would spam requests the whole time.
void requestNamesOverSerial(int rev) {
  if (!wiredActive()) return;
  unsigned long now = millis();
  if (lastNamesRequestMs != 0 && now - lastNamesRequestMs < 3000UL) return;
  lastNamesRequestMs = now;
  Serial.printf("#WANTNAMES %d\n", rev);
}

void handleNamesHeader(const char *args) {
  int rev = -1, count = 0;
  if (sscanf(args, "%d %d", &rev, &count) != 2) return;
  if (count < 0) return;
  nameXferRev = rev;
  nameXferCount = count;
  for (int i = 0; i < MAX_STOCKS; i++) nameRowsSeen[i] = 0;
}

void handleNameRow(const char *args) {
  // Only accept rows while the stock page is actually on screen: these are
  // blitted straight to the panel, so drawing them over another page would
  // corrupt it - and the request is re-sent when the page comes back.
  if (effectiveMode() != MODE_STOCK) return;

  int rev = -1, strip = -1, row = -1, consumed = 0;
  if (sscanf(args, "%d %d %d %n", &rev, &strip, &row, &consumed) < 3) return;
  if (consumed <= 0) return;
  if (rev != nameXferRev) return;                       // stale or no header yet
  if (strip < 0 || strip >= MAX_STOCKS) return;
  if (row < 0 || row >= STOCK_NAME_H) return;

  const size_t rowBytes = (size_t)STOCK_NAME_W * 2;
  if (base64Decode(args + consumed, (uint8_t *)rowBuf, sizeof(rowBuf)) != rowBytes) return;

  if (strip < stockCount) tft.pushImage(70, 10 + strip * 54 + row, STOCK_NAME_W, 1, rowBuf);
  nameRowsSeen[strip] |= (uint16_t)(1u << row);

  const uint16_t full =
      (STOCK_NAME_H >= 16) ? 0xFFFF : (uint16_t)((1u << STOCK_NAME_H) - 1);
  int expect = nameXferCount < MAX_STOCKS ? nameXferCount : MAX_STOCKS;
  for (int i = 0; i < expect; i++)
    if (nameRowsSeen[i] != full) return;
  stockNamesDrawnRev = nameXferRev;   // whole set landed
  Serial.printf("#NAMESOK %d\n", nameXferRev);
}

void handleSerialFrame(char *line) {
  lastSerialFrameMs = millis();
  wiredEverLinked = true;
  if (!strncmp(line, "#HELLO", 6)) {
    JsonDocument doc;
    fillDeviceInfo(doc);
    Serial.print("#DEVICE ");
    serializeJson(doc, Serial);
    Serial.println();
    return;
  }
  if (!strncmp(line, "#STATUS ", 8)) {
    if (parseStatusJson(String(line + 8))) {
      lastSuccessMs = millis();
      everPolled = true;
      showMainUiIfNeeded();
      DisplayMode eff = effectiveMode();
      if (eff != MODE_STOCK && eff != MODE_UP && eff == lastEffectiveMode) {
        if (updateActiveApp()) drawActiveApp();
        else refreshActiveApp();
      }
    }
    return;
  }
  if (!strncmp(line, "#STOCK ", 7)) {
    handleStockPayload(String(line + 7));
    return;
  }
  if (!strncmp(line, "#NAMES ", 7)) {
    handleNamesHeader(line + 7);
    return;
  }
  if (!strncmp(line, "#UP ", 4)) { handleUpPayload(String(line + 4)); return; }
  if (!strncmp(line, "#UPBEGIN ", 9)) { beginUpTransfer(atoi(line + 9)); return; }
  if (!strncmp(line, "#UPROW ", 7)) { handleUpRow(line + 7); return; }
  if (!strncmp(line, "#UPEND ", 7)) {
    int rev = atoi(line + 7);
    if (endUpTransfer(rev)) Serial.printf("#UPOK %d\n", rev);
    return;
  }
  if (!strncmp(line, "#NAMEROW ", 9)) {
    handleNameRow(line + 9);
    return;
  }
  if (!strncmp(line, "#CMD ", 5)) {
    JsonDocument doc;
    if (deserializeJson(doc, line + 5)) return;
    if (doc["brightness"].is<int>()) {
      brightness = constrain(doc["brightness"].as<int>(), 0, 100);
      applyBrightness();
      saveBrightness();
    }
    if (doc["screen_on"].is<bool>()) {
      setScreenPower(doc["screen_on"].as<bool>());
    }
    const char *mode = doc["display"] | (const char *)nullptr;
    if (mode) {
      String m(mode);
      if (m == "auto") displayMode = MODE_AUTO;
      else if (m == "claude" || m == "grok") displayMode = MODE_CLAUDE;
      else if (m == "codex") displayMode = MODE_CODEX;
      else if (m == "gemini") displayMode = MODE_GEMINI;
      else if (m == "stock") displayMode = MODE_STOCK;
      else if (m == "up") displayMode = MODE_UP;
      // the effectiveMode transition handler in loop() repaints the chrome
    }
    return;
  }
}

// Drains the UART, splitting on newlines; frames start with '#', everything
// else (line noise, echoes) is dropped.
void pumpSerial() {
  while (Serial.available()) {
    char ch = (char)Serial.read();
    if (ch == '\n' || ch == '\r') {
      if (serialLineLen > 0 && serialLine[0] == '#') {
        serialLine[serialLineLen] = 0;
        handleSerialFrame(serialLine);
      }
      serialLineLen = 0;
    } else if (serialLineLen < sizeof(serialLine) - 1) {
      serialLine[serialLineLen++] = ch;
    } else {
      serialLineLen = 0; // oversized line: drop it
    }
  }
}

// ---------- web admin ----------

String htmlEscape(const String &s) {
  String out = s;
  out.replace("&", "&amp;");
  out.replace("<", "&lt;");
  out.replace(">", "&gt;");
  out.replace("\"", "&quot;");
  return out;
}

void handleRoot() {
  String age = everPolled ? String((millis() - lastSuccessMs) / 1000) + "s ago" : "never";
  String html;
  html.reserve(3072);
  html += "<!DOCTYPE html><html><head><meta charset='utf-8'>";
  html += "<meta name='viewport' content='width=device-width, initial-scale=1'>";
  html += "<title>AI Clock 设置</title>";
  html += "<style>body{font-family:-apple-system,sans-serif;max-width:480px;margin:24px "
          "auto;padding:0 16px;color:#222} h1{font-size:20px} label{display:block;margin-top:16px;font-weight:600}"
          "input{width:100%;box-sizing:border-box;padding:8px;font-size:16px;margin-top:4px}"
          "button{margin-top:16px;padding:10px 20px;font-size:16px;background:#2563eb;color:#fff;"
          "border:none;border-radius:6px}"
          "table{margin-top:20px;border-collapse:collapse;width:100%}"
          "td{padding:4px 8px;border-bottom:1px solid #eee;font-size:14px}"
          ".dot{display:inline-block;width:10px;height:10px;border-radius:50%;margin-right:6px}"
          "</style></head><body>";
  html += "<h1>AI Clock 设置</h1>";

  html += "<form method='POST' action='/save'>";
  html += "<label>Bridge host (ip:port)</label>";
  html += "<input name='bridge' value='" + htmlEscape(bridgeHost) + "' placeholder='192.168.1.181:8765'>";
  html += "<button type='submit'>保存</button>";
  html += "</form>";

  // Backlight brightness slider: applies live on release (PWM, persisted).
  html += "<h2 style='font-size:16px;margin-top:28px'>屏幕亮度</h2>";
  html += "<input type='range' min='0' max='100' value='" + String(brightness) + "' id='bri' "
          "oninput=\"document.getElementById('briv').textContent=this.value+'%'\" "
          "onchange=\"fetch('/api/brightness',{method:'POST',headers:{'Content-Type':"
          "'application/x-www-form-urlencoded'},body:'level='+this.value})\">";
  html += "<div style='font-size:13px;color:#555'>当前：<span id='briv'>" + String(brightness) +
          "%</span>（0 = 熄屏，设置立即生效并记住）</div>";

  // On-device GIF upload: replaces a character's animation without reflashing.
  html += "<h2 style='font-size:16px;margin-top:28px'>桌宠动画（上传 GIF）</h2>";
  html += "<p style='font-size:13px;color:#555'>上传一个 .gif，设备会在板上解码并缩放到对应角色的尺寸，"
          "立刻替换动画，无需重新编译或烧录。GIF 太大可能因内存不足解码失败，换小一点的即可。</p>";
  html += "<form id='gifForm' method='POST' enctype='multipart/form-data' onsubmit='return setGifAction()'>";
  html += "<label>角色</label>";
  html += "<select id='gifTarget'><option value='claude'>Grok</option><option value='codex'>Codex</option><option value='gemini'>Gemini</option></select>";
  html += "<label>GIF 文件</label><input type='file' name='file' accept='.gif' required>";
  html += "<button type='submit'>上传并应用</button>";
  html += "</form>";
  html += "<script>function setGifAction(){"
          "document.getElementById('gifForm').action='/sprite/'+document.getElementById('gifTarget').value;"
          "return true;}</script>";

  html += "<table>";
  html += "<tr><td>WiFi SSID</td><td>" + htmlEscape(WiFi.SSID()) + "</td></tr>";
  html += "<tr><td>设备 IP</td><td>" + WiFi.localIP().toString() + "</td></tr>";
  html += "<tr><td>上次桥接更新</td><td>" + age + "</td></tr>";
  html += "<tr><td>Grok</td><td>" + htmlEscape(claudeStatus.status) + ", " +
          formatTokens(claudeStatus.tokensToday) + " tok</td></tr>";
  html += "<tr><td>Codex</td><td>" + htmlEscape(codexStatus.status) + ", " +
          formatTokens(codexStatus.tokensToday) + " tok, " +
          (codexStatus.primaryPct >= 0 ? "5h " + String(codexStatus.primaryPct, 0) + "%"
           : codexStatus.weeklyPct >= 0 ? "Wk " + String(codexStatus.weeklyPct, 0) + "%"
                                        : "5h ?") + "</td></tr>";
  html += "</table>";

  html += "<form method='POST' action='/reset-wifi' onsubmit=\"return confirm('清除 WiFi "
          "设置并重启？设备会开启配网热点。');\">";
  html += "<button type='submit' style='background:#dc2626'>重置 WiFi</button>";
  html += "</form>";

  html += "</body></html>";
  webServer.send(200, "text/html", html);
}

void handleSave() {
  String newHost = webServer.arg("bridge");
  newHost.trim();
  bridgeHost = newHost;
  saveBridgeHost(bridgeHost);
  Serial.printf("[web] bridge host updated to '%s'\n", bridgeHost.c_str());
  webServer.sendHeader("Location", "/");
  webServer.send(303);
}

// ---------- JSON API for the Mac app ----------

const char *displayModeName(DisplayMode m) {
  if (m == MODE_CLAUDE) return "claude";
  if (m == MODE_CODEX) return "codex";
  if (m == MODE_GEMINI) return "gemini";
  if (m == MODE_STOCK) return "stock";
  if (m == MODE_UP) return "up";
  return "auto";
}

void handleApiInfo() {
  JsonDocument doc;
  fillDeviceInfo(doc);
  String out;
  serializeJson(doc, out);
  webServer.send(200, "application/json", out);
}

void handleApiDisplay() {
  String mode = webServer.arg("mode");
  if (mode == "auto") displayMode = MODE_AUTO;
  else if (mode == "claude" || mode == "grok") displayMode = MODE_CLAUDE;
  else if (mode == "codex") displayMode = MODE_CODEX;
  else if (mode == "gemini") displayMode = MODE_GEMINI;
  else if (mode == "stock") displayMode = MODE_STOCK;
  else if (mode == "up") displayMode = MODE_UP;
  else {
    webServer.send(400, "text/plain", "mode must be auto|claude|codex|gemini|stock|up");
    return;
  }
  Serial.printf("[api] display mode = %s\n", mode.c_str());
  if (displayMode == MODE_STOCK) {
    stockChromeDrawn = false;
    lastStockPollMs = 0; // poll + draw on the next loop tick
  } else if (displayMode == MODE_UP) {
    upChromeDrawn = false;
    lastUpPollMs = 0;
  } else {
    DisplayMode eff = effectiveMode();
    if (eff != MODE_STOCK && eff != MODE_UP) {
      updateActiveApp();
      drawActiveApp(); // repaint the assistant page on mode change
    }
  }
  webServer.send(200, "text/plain", "ok");
}

void handleApiBrightness() {
  String levelArg = webServer.arg("level");
  if (levelArg.length() == 0) {
    webServer.send(400, "text/plain", "missing level (0-100)");
    return;
  }
  int level = levelArg.toInt();
  if (level < 0) level = 0;
  if (level > 100) level = 100;
  brightness = level;
  applyBrightness();
  saveBrightness();
  Serial.printf("[api] brightness = %d\n", brightness);
  webServer.send(200, "text/plain", "ok");
}

void handleApiScreen() {
  String onArg = webServer.arg("on");
  onArg.toLowerCase();
  bool on;
  if (onArg == "1" || onArg == "true" || onArg == "on") {
    on = true;
  } else if (onArg == "0" || onArg == "false" || onArg == "off") {
    on = false;
  } else {
    webServer.send(400, "text/plain", "missing or invalid on (0|1)");
    return;
  }
  setScreenPower(on);
  Serial.printf("[api] screen power = %s (brightness remains %d)\n",
                screenPowerOn ? "on" : "off", brightness);
  webServer.send(200, "text/plain", "ok");
}

void handleApiBridge() {
  String newHost = webServer.arg("host");
  newHost.trim();
  if (newHost.length() == 0) {
    webServer.send(400, "text/plain", "missing host");
    return;
  }
  bridgeHost = newHost;
  saveBridgeHost(bridgeHost);
  Serial.printf("[api] bridge host = '%s'\n", bridgeHost.c_str());
  webServer.send(200, "text/plain", "ok");
  lastPollMs = 0; // poll the new bridge on the next loop tick
}

void handleApiStatus() {
  String payload = webServer.arg("plain");
  if (payload.length() == 0 || !parseStatusJson(payload)) {
    webServer.send(400, "text/plain", "bad json");
    return;
  }
  lastSuccessMs = millis();
  everPolled = true;
  lastPollMs = lastSuccessMs;
  showMainUiIfNeeded();
  DisplayMode eff = effectiveMode();
  if (eff != MODE_STOCK && eff != MODE_UP && eff == lastEffectiveMode) {
    if (updateActiveApp()) drawActiveApp();
    else refreshActiveApp();
  }
  webServer.send(200, "text/plain", "ok");
}

// Streams the animation currently in use for a slot, in the same wire format
// as the custom .bin: [1 byte frame count][RGB565 frames...]. Lets the Mac
// app mirror exactly what the device is showing (custom upload or built-in).
void handleSpriteRaw(ActiveApp slot) {
  bool custom = slot == APP_GEMINI ? geminiCustom : slot == APP_CODEX ? codexCustom : claudeCustom;
  const char *binPath = slot == APP_GEMINI ? GEMINI_SPRITE_FILE : slot == APP_CODEX ? CODEX_SPRITE_FILE : CLAUDE_SPRITE_FILE;
  if (custom) {
    File f = LittleFS.open(binPath, "r");
    if (f) {
      webServer.streamFile(f, "application/octet-stream");
      f.close();
      return;
    }
  }
  int frames = slot == APP_GEMINI ? GEMINI_SPRITE_FRAMES : slot == APP_CODEX ? CODEX_SPRITE_FRAMES : CLAUDE_SPRITE_FRAMES;
  int w = slot == APP_GEMINI ? GEMINI_SPRITE_W : slot == APP_CODEX ? CODEX_SPRITE_W : CLAUDE_SPRITE_W;
  int h = slot == APP_GEMINI ? GEMINI_SPRITE_H : slot == APP_CODEX ? CODEX_SPRITE_H : CLAUDE_SPRITE_H;
  const uint16_t *const *arr = slot == APP_GEMINI ? gemini_sprite_frames : slot == APP_CODEX ? codex_sprite_frames : claude_sprite_frames;
  size_t frameBytes = (size_t)w * h * 2;
  webServer.setContentLength(1 + (size_t)frames * frameBytes);
  webServer.send(200, "application/octet-stream", "");
  uint8_t cnt = (uint8_t)frames;
  webServer.sendContent((const char *)&cnt, 1);
  for (int i = 0; i < frames; i++) {
    webServer.sendContent_P((PGM_P)arr[i], frameBytes);
    yield();
  }
}

// Removes a custom sprite so the compiled-in default animation comes back.
void handleSpriteReset(ActiveApp slot) {
  const char *binPath = slot == APP_GEMINI ? GEMINI_SPRITE_FILE : slot == APP_CODEX ? CODEX_SPRITE_FILE : CLAUDE_SPRITE_FILE;
  LittleFS.remove(binPath);
  spriteRev++;
  loadCustomSpriteState();
  if (slot == APP_GEMINI) geminiFrame = 0;
  else if (slot == APP_CODEX) codexFrame = 0;
  else claudeFrame = 0;
  if (currentApp == slot) drawActiveApp();
  webServer.send(200, "text/plain", "ok");
}

void handleResetWifi() {
  webServer.send(200, "text/html", "<html><body>Resetting WiFi, device will restart...</body></html>");
  delay(200);
  WiFiManager wm;
  wm.resetSettings();
  ESP.restart();
}

// ---------- on-device GIF decode (AnimatedGIF) ----------
// AnimatedGIF hands us the image one horizontal line at a time (via the draw
// callback) at the GIF's native resolution, so we never need a full-canvas
// buffer. We nearest-neighbour rescale into the target slot size and stream the
// result straight to the .bin one target row at a time. Because the .bin can't
// hold a whole frame in RAM to composite against, GIFs that only re-encode a
// changed sub-rectangle (the common optimizer output, disposal method 1) are
// composited by reading the *previous frame's* rows back out of the .bin we're
// writing. (Disposal method 2 "restore to background" isn't distinguished -
// uncovered pixels keep the previous frame instead of clearing; fine for the
// looping character animations this is for.)

struct GifDecodeCtx {
  int canvasW, canvasH; // GIF native size
  int targetW, targetH; // slot size we're rescaling down to
  size_t rowBytes;      // targetW * 2
  File out;             // output .bin, written sequentially
  File prevFile;        // previous frame in the .bin, read sequentially for compositing
  bool hasPrev;         // false for frame 0 (nothing to composite over -> black)
  int producedRow;      // next target row still owed for the current frame
};

static File gifReadFile; // one decode runs at a time, so a single handle is fine

void *gifOpenCB(const char *fname, int32_t *pSize) {
  gifReadFile = LittleFS.open(fname, "r");
  if (!gifReadFile) return nullptr;
  *pSize = (int32_t)gifReadFile.size();
  return (void *)&gifReadFile;
}

void gifCloseCB(void *) {
  if (gifReadFile) gifReadFile.close();
}

int32_t gifReadCB(GIFFILE *pFile, uint8_t *pBuf, int32_t iLen) {
  File *f = (File *)pFile->fHandle;
  // AnimatedGIF's own SD example keeps this one-byte-short guard near EOF.
  if ((pFile->iSize - pFile->iPos) < iLen) iLen = pFile->iSize - pFile->iPos - 1;
  if (iLen <= 0) return 0;
  int32_t n = (int32_t)f->read(pBuf, iLen);
  pFile->iPos = (int32_t)f->position();
  return n;
}

int32_t gifSeekCB(GIFFILE *pFile, int32_t iPosition) {
  File *f = (File *)pFile->fHandle;
  f->seek(iPosition);
  pFile->iPos = iPosition;
  return iPosition;
}

// Loads the next previous-frame row into prevRowBuf (black if there's no
// previous frame). Reads are sequential and stay aligned with producedRow.
static void readPrevRow(GifDecodeCtx *ctx) {
  if (ctx->hasPrev)
    ctx->prevFile.read((uint8_t *)prevRowBuf, ctx->rowBytes);
  else
    memset(prevRowBuf, 0, ctx->rowBytes);
}

// Appends the current rowBuf as the next output row.
static void emitRow(GifDecodeCtx *ctx) {
  ctx->out.write((const uint8_t *)rowBuf, ctx->rowBytes);
  ctx->producedRow++;
}

// Emits a row that this frame doesn't touch: a straight copy of the previous
// frame (top/bottom gaps of a partial frame).
static void emitPrevRow(GifDecodeCtx *ctx) {
  readPrevRow(ctx);
  memcpy(rowBuf, prevRowBuf, ctx->rowBytes);
  emitRow(ctx);
}

// Rescales one decoded native line into target rows, compositing over the
// previous frame, and streams every target row it can now finalize.
void gifDrawCB(GIFDRAW *pDraw) {
  GifDecodeCtx *ctx = (GifDecodeCtx *)pDraw->pUser;
  int sy = pDraw->iY + pDraw->y; // absolute source line on the GIF canvas
  if (sy < 0 || sy >= ctx->canvasH) return;

  const uint8_t *pal = pDraw->pPalette24; // RGB888, 256 entries
  const uint8_t *src = pDraw->pPixels;    // palette indices, one per pixel of this line
  bool hasTrans = pDraw->ucHasTransparency;
  uint8_t transIdx = pDraw->ucTransparent;

  // Emit every target row whose nearest source line is <= sy and isn't done yet.
  while (ctx->producedRow < ctx->targetH) {
    int ty = ctx->producedRow;
    int srcRow = (int)((long)ty * ctx->canvasH / ctx->targetH);
    if (srcRow > sy) break;                       // needs a later source line
    if (srcRow < sy) { emitPrevRow(ctx); continue; } // source line was skipped -> previous frame

    // srcRow == sy: composite this source line over the previous frame's row.
    readPrevRow(ctx);
    memcpy(rowBuf, prevRowBuf, ctx->rowBytes);
    for (int tx = 0; tx < ctx->targetW; tx++) {
      int sx = (int)((long)tx * ctx->canvasW / ctx->targetW);
      int rel = sx - pDraw->iX;
      if (rel < 0 || rel >= pDraw->iWidth) continue; // outside this frame's rect: keep previous pixel
      uint8_t idx = src[rel];
      if (hasTrans && idx == transIdx) continue;     // transparent: keep previous pixel
      uint8_t r = pal[idx * 3 + 0], g = pal[idx * 3 + 1], b = pal[idx * 3 + 2];
      uint16_t val = ((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3);
      rowBuf[tx] = (uint16_t)(((val & 0xFF) << 8) | (val >> 8)); // byte-swap to match convert_sprites.py
    }
    emitRow(ctx);
  }
}

// Decodes gifPath into binPath in the [count][frames...] wire format the
// display path reads. Returns false on open/decode failure.
bool decodeGifToBin(const char *gifPath, const char *binPath, int targetW, int targetH) {
  // AnimatedGIF's internal state (~24KB of LZW/line/palette buffers) is big, so
  // allocate it on the heap only for the duration of a decode rather than
  // paying for it in .bss for the whole uptime.
  AnimatedGIF *gif = new AnimatedGIF();
  if (!gif) return false;
  gif->begin(GIF_PALETTE_RGB888);
  if (!gif->open(gifPath, gifOpenCB, gifCloseCB, gifReadCB, gifSeekCB, gifDrawCB)) {
    Serial.printf("[gif] open failed err=%d\n", gif->getLastError());
    delete gif;
    return false;
  }

  GifDecodeCtx ctx;
  ctx.canvasW = gif->getCanvasWidth();
  ctx.canvasH = gif->getCanvasHeight();
  ctx.targetW = targetW;
  ctx.targetH = targetH;
  ctx.rowBytes = (size_t)targetW * 2;
  ctx.hasPrev = false;
  size_t frameBytes = (size_t)targetW * targetH * 2;

  ctx.out = LittleFS.open(binPath, "w");
  if (!ctx.out) {
    gif->close();
    delete gif;
    return false;
  }
  ctx.out.write((uint8_t)0); // placeholder frame count, patched once we know the total

  uint8_t count = 0;
  int delayMs = 0, more = 1;
  while (count < MAX_CUSTOM_FRAMES) {
    ctx.producedRow = 0;
    ctx.hasPrev = false;
    if (count > 0) {
      ctx.out.flush(); // make the just-written previous frame visible to the read handle
      ctx.prevFile = LittleFS.open(binPath, "r");
      ctx.hasPrev = (bool)ctx.prevFile;
      if (ctx.hasPrev) ctx.prevFile.seek(1 + (size_t)(count - 1) * frameBytes);
    }

    more = gif->playFrame(false, &delayMs, &ctx);

    if (more >= 0) {
      // finalize any bottom rows this frame never touched
      while (ctx.producedRow < ctx.targetH) emitPrevRow(&ctx);
      count++;
    }
    if (ctx.prevFile) ctx.prevFile.close();
    if (more <= 0) break; // 0 = last frame, <0 = decode error
    yield();              // feed the WDT between frames
  }
  gif->close();
  delete gif;
  ctx.out.close();

  if (count == 0) {
    LittleFS.remove(binPath);
    return false;
  }
  File patch = LittleFS.open(binPath, "r+");
  if (patch) {
    patch.seek(0);
    patch.write(count);
    patch.close();
  }
  Serial.printf("[gif] decoded %d frame(s) %dx%d -> %dx%d\n", count, ctx.canvasW, ctx.canvasH, targetW, targetH);
  return true;
}

// ---------- sprite upload (raw .gif -> on-device decode) ----------
// ESP8266WebServer fully buffers a plain POST body into a heap String before
// the handler runs, which a whole GIF would blow RAM on - so we take the
// upload over its streaming multipart/HTTPUpload path, writing the raw .gif to
// LittleFS in small chunks, then decode it on the done callback.
File uploadFile;

void handleSpriteUploadChunk(const char *gifPath) {
  HTTPUpload &upload = webServer.upload();
  if (upload.status == UPLOAD_FILE_START) {
    uploadFile = LittleFS.open(gifPath, "w");
  } else if (upload.status == UPLOAD_FILE_WRITE) {
    if (uploadFile) uploadFile.write(upload.buf, upload.currentSize);
  } else if (upload.status == UPLOAD_FILE_END || upload.status == UPLOAD_FILE_ABORTED) {
    if (uploadFile) uploadFile.close();
  }
}

void handleSpriteUploadDone(ActiveApp slot) {
  const char *gifPath = slot == APP_GEMINI ? GEMINI_GIF_FILE : slot == APP_CODEX ? CODEX_GIF_FILE : CLAUDE_GIF_FILE;
  const char *binPath = slot == APP_GEMINI ? GEMINI_SPRITE_FILE : slot == APP_CODEX ? CODEX_SPRITE_FILE : CLAUDE_SPRITE_FILE;
  int tw = slot == APP_GEMINI ? GEMINI_SPRITE_W : slot == APP_CODEX ? CODEX_SPRITE_W : CLAUDE_SPRITE_W;
  int th = slot == APP_GEMINI ? GEMINI_SPRITE_H : slot == APP_CODEX ? CODEX_SPRITE_H : CLAUDE_SPRITE_H;

  bool ok = decodeGifToBin(gifPath, binPath, tw, th);
  LittleFS.remove(gifPath); // temp raw gif no longer needed once decoded

  spriteRev++;
  loadCustomSpriteState();
  if (slot == APP_GEMINI) geminiFrame = 0;
  else if (slot == APP_CODEX) codexFrame = 0;
  else claudeFrame = 0;
  if (currentApp == slot) drawActiveApp();

  if (ok) {
    webServer.send(200, "text/plain", "ok");
    Serial.println("[sprite] gif decoded & applied");
  } else {
    webServer.send(500, "text/plain", "gif decode failed (too large or unsupported?)");
    Serial.println("[sprite] gif decode FAILED");
  }
}

void setupWebServer() {
  webServer.on("/", HTTP_GET, handleRoot);
  webServer.on("/save", HTTP_POST, handleSave);
  webServer.on("/reset-wifi", HTTP_POST, handleResetWifi);
  webServer.on("/api/info", HTTP_GET, handleApiInfo);
  webServer.on("/api/display", HTTP_POST, handleApiDisplay);
  webServer.on("/api/bridge", HTTP_POST, handleApiBridge);
  webServer.on("/api/brightness", HTTP_POST, handleApiBrightness);
  webServer.on("/api/screen", HTTP_POST, handleApiScreen);
  webServer.on("/api/status", HTTP_POST, handleApiStatus);
  webServer.on("/sprite/claude/reset", HTTP_POST, []() { handleSpriteReset(APP_CLAUDE); });
  webServer.on("/sprite/codex/reset", HTTP_POST, []() { handleSpriteReset(APP_CODEX); });
  webServer.on("/sprite/gemini/reset", HTTP_POST, []() { handleSpriteReset(APP_GEMINI); });
  webServer.on("/sprite/claude/raw", HTTP_GET, []() { handleSpriteRaw(APP_CLAUDE); });
  webServer.on("/sprite/codex/raw", HTTP_GET, []() { handleSpriteRaw(APP_CODEX); });
  webServer.on("/sprite/gemini/raw", HTTP_GET, []() { handleSpriteRaw(APP_GEMINI); });
  webServer.on(
      "/sprite/claude", HTTP_POST, []() { handleSpriteUploadDone(APP_CLAUDE); },
      []() { handleSpriteUploadChunk(CLAUDE_GIF_FILE); });
  webServer.on(
      "/sprite/codex", HTTP_POST, []() { handleSpriteUploadDone(APP_CODEX); },
      []() { handleSpriteUploadChunk(CODEX_GIF_FILE); });
  webServer.on(
      "/sprite/gemini", HTTP_POST, []() { handleSpriteUploadDone(APP_GEMINI); },
      []() { handleSpriteUploadChunk(GEMINI_GIF_FILE); });
  webServer.begin();
  Serial.printf("[web] admin server listening on http://%s/\n", WiFi.localIP().toString().c_str());
}

// ---------- Arduino entry points ----------

void setup() {
  Serial.setRxBufferSize(2048); // a serial #STATUS frame (~600B) must survive a slow draw
  Serial.begin(115200);
  LittleFS.begin();
  loadBridgeHost();
  loadBrightness();
  loadCustomSpriteState();

  tft.init();
  tft.setRotation(0);
  tft.fillScreen(TFT_BLACK);
  analogWriteFreq(BRIGHTNESS_PWM_FREQ);
  analogWriteRange(100); // duty maps 1:1 to a 0-100 percentage
  applyBrightness();

  setupWiFi();

  if (WiFi.status() == WL_CONNECTED) {
    setupWebServer();
    webServerStarted = true;

    tft.fillScreen(TFT_BLACK);
    tft.setTextDatum(TL_DATUM);
    tft.setTextColor(TFT_WHITE, TFT_BLACK);
    tft.drawString("WiFi connected", 8, 70, 2);
    tft.drawString("Admin page:", 8, 100, 2);
    tft.setTextColor(TFT_YELLOW, TFT_BLACK);
    tft.drawString("http://" + WiFi.localIP().toString(), 8, 125, 2);
    delay(3000);

    showMainUiIfNeeded();
    pollBridge();
  }
  // else: the config-portal screen stays up; either the user configures WiFi
  // (handled in loop) or serial #STATUS frames arrive and take the screen over
}

void loop() {
  wifiManager.process(); // keeps the config portal alive until WiFi is set up
  pumpSerial();          // wired (USB) bridge frames

  if (!webServerStarted && WiFi.status() == WL_CONNECTED) {
    // WiFi came up after boot (portal or slow AP); the portal has released
    // port 80 by now, so the admin server can bind it
    setupWebServer();
    webServerStarted = true;
    showMainUiIfNeeded();
    lastPollMs = 0; // poll the bridge right away
  }
  if (webServerStarted) webServer.handleClient();
  if (!mainUiShown) return; // config-portal screen is up, nothing to animate

  unsigned long nowMs = millis();

  // On a transition, reset the incoming mode's chrome so it repaints cleanly,
  // and repaint the pet immediately when returning to it.
  DisplayMode eff = effectiveMode();
  if (eff != lastEffectiveMode) {
    lastEffectiveMode = eff;
    if (eff == MODE_STOCK) {
      stockChromeDrawn = false;
      lastStockPollMs = 0;
    } else if (eff == MODE_UP) {
      upChromeDrawn = false;
      lastUpPollMs = 0;
    } else {
      updateActiveApp();
      drawActiveApp();
    }
  }

  if (eff == MODE_UP) {
    if (nowMs - lastUpPollMs >= UP_POLL_INTERVAL_MS) {
      lastUpPollMs = nowMs;
      if (!wiredActive()) pollUp();
    }
    if (wiredActive()) requestUpOverSerial();
    drawUpScreen();
    // In auto mode this is the UP rotation slot: keep stepping the rotation so
    // it hands back to Grok (the transition above repaints the pet).
    if (displayMode == MODE_AUTO) updateActiveApp();
  } else if (eff == MODE_STOCK) {
    // stock watchlist: HTTP poll unless the serial link is pushing #STOCK
    if (nowMs - lastStockPollMs >= STOCK_POLL_INTERVAL_MS) {
      lastStockPollMs = nowMs;
      if (!wiredActive()) pollStock();
    }
    if (!stockChromeDrawn || stockDirty) drawStockScreen();
  } else {
    // sprite walk-cycle animation (only advances while that app is showing)
    if (nowMs - lastAnimMs >= ANIM_INTERVAL_MS) {
      lastAnimMs = nowMs;
      bool claudeWorking = claudeStatus.status == "working";
      bool codexWorking = codexStatus.status == "working";
      bool geminiWorking = geminiStatus.status == "working";
      if (showingCd != CD_NONE) {
        // countdown owns the center area: no sprite frames over it
      } else if (currentApp == APP_CLAUDE && claudeWorking) {
        claudeFrame = (claudeFrame + 1) % claudeFrameCount();
        drawClaudeSprite(claudeFrame);
      } else if (currentApp == APP_CODEX && codexWorking) {
        codexFrame = (codexFrame + 1) % codexFrameCount();
        drawCodexSprite(codexFrame);
      } else if (currentApp == APP_GEMINI && geminiWorking) {
        geminiFrame = (geminiFrame + 1) % geminiFrameCount();
        drawGeminiSprite(geminiFrame);
      }
    }

    // countdown seconds tick locally between bridge polls
    static unsigned long lastCdTickMs = 0;
    if (showingCd != CD_NONE && nowMs - lastCdTickMs >= 1000) {
      lastCdTickMs = nowMs;
      drawCountdown(false);
    }

    // "urgent" flash toggle (faster 180ms strobe on approval/question)
    unsigned long flashPeriod = (!bridgeStale() && currentAppAttention() != ATTN_NONE)
                                    ? ALERT_FLASH_INTERVAL_MS : FLASH_INTERVAL_MS;
    if (nowMs - lastFlashMs >= flashPeriod) {
      lastFlashMs = nowMs;
      flashOn = !flashOn;
      if (bridgeStale()) {
        redrawRingOnly();
      } else if (currentAppAttention() != ATTN_NONE) {
        drawAlertBorder(currentAppAttention(), flashOn);
      }
    }

    // alternate which app is shown when neither/both are uniquely working
    if (updateActiveApp()) {
      drawActiveApp();
    }

    // The UP page joins the idle rotation in auto mode. Over USB its image
    // arrives in row frames, so fetch it in the background (cached in
    // LittleFS, only when the revision changed) - the slot then opens on the
    // picture instead of "Waiting for bridge...". WiFi fetches on entry.
    if (displayMode == MODE_AUTO && wiredActive()) requestUpOverSerial();
  }

  // status poll continues in every mode (feeds /api/info and the web page).
  // Wired-first: while serial frames are flowing, skip HTTP polling entirely
  // (works around AP client isolation, and avoids double updates).
  if (nowMs - lastPollMs >= BRIDGE_POLL_INTERVAL_MS) {
    lastPollMs = nowMs;
    if (!wiredActive()) pollBridge();
  }
}
