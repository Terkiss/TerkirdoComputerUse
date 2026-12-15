using TerkirdoComputer.Core;

namespace TerkirdoComputer.Rest;

public static class SwaggerDocHelper
{
    public static string GetOpenApiJson(int port)
    {
        return $$"""
{
  "openapi": "3.0.3",
  "info": {
    "title": "TerkirdoComputer REST & WebSocket Real-Time I/O API",
    "description": "Zero-Dependency Windows Computer Use & Pure Real-Time I/O Engine ({{BuildInfo.SuiteLabel}}) REST + Full-Duplex WebSocket Daemon by Terukirdo.",
    "version": "{{BuildInfo.Version}}"
  },
  "x-tkin-layout": {
    "name": "TKIN",
    "format": "<IBBHIiihBB6BH",
    "endianness": "little",
    "packetBytes": 32,
    "magic": "0x4E494B54",
    "magicAscii": "TKIN",
    "version": 1,
    "ops": {
      "MouseMoveRel": 1,
      "MouseMoveAbs": 2,
      "MouseButton": 3,
      "MouseWheel": 4,
      "KeySetState": 5,
      "KeyTap": 6,
      "CombinedTick": 7,
      "ReleaseAll": 8,
      "Ping": 255
    },
    "coordSpaces": {
      "Screen": 0,
      "Window": 1,
      "Client": 2,
      "Image": 3,
      "Normalized": 4,
      "Vlm1000": 5
    },
    "flags": {
      "CoordSpaceMask": "0x0007",
      "IsAbsolute": "0x0008",
      "ApplyButtons": "0x0010",
      "ApplyKeys": "0x0020",
      "KeysAreTap": "0x0040",
      "FocusInterlock": "0x0080",
      "RequestAck": "0x0100",
      "WheelHoriz": "0x0200",
      "UseScanCode": "0x0400",
      "ReservedMask": "0xF800"
    },
    "buttons": {
      "Left": "0x01",
      "Right": "0x02",
      "Middle": "0x04",
      "X1": "0x08",
      "X2": "0x10",
      "ReservedMask": "0xE0"
    }
  },
  "servers": [
    {
      "url": "http://127.0.0.1:{{port}}",
      "description": "Local loopback daemon"
    }
  ],
  "components": {
    "securitySchemes": {
      "BearerAuth": {
        "type": "http",
        "scheme": "bearer",
        "description": "Provide the 256-bit Bearer token from ~/.terkirdo/serve.token"
      },
      "CustomToken": {
        "type": "apiKey",
        "in": "header",
        "name": "X-Terkirdo-Token",
        "description": "Custom token header for agent integration"
      }
    }
  },
  "security": [
    { "BearerAuth": [] },
    { "CustomToken": [] }
  ],
  "paths": {
    "/health": {
      "get": {
        "summary": "Daemon Health Check",
        "security": [],
        "responses": {
          "200": { "description": "Daemon is healthy or draining" }
        }
      }
    },
    "/discover": {
      "get": {
        "summary": "Gateway Port Discovery & Handoff (인도인접)",
        "description": "Returns active CUA daemon URL and port for multi-port handoff.",
        "security": [],
        "responses": {
          "200": { "description": "Active daemon discovery info" }
        }
      }
    },
    "/api/discover": {
      "get": {
        "summary": "Gateway Discovery Redirect",
        "description": "Public discovery alias that redirects to /discover for active CUA daemon handoff.",
        "security": [],
        "responses": {
          "200": { "description": "Active daemon discovery info" },
          "302": { "description": "Redirect to /discover" }
        }
      }
    },
    "/openapi.json": {
      "get": {
        "summary": "OpenAPI 3.0.3 Specification JSON",
        "security": [],
        "responses": {
          "200": { "description": "OpenAPI 3.0.3 JSON document" }
        }
      }
    },
    "/swagger": {
      "get": {
        "summary": "Interactive Swagger UI",
        "security": [],
        "responses": {
          "200": { "description": "Swagger UI HTML" }
        }
      }
    },
    "/swagger/index.html": {
      "get": {
        "summary": "Interactive Swagger UI (Index Alias)",
        "security": [],
        "responses": {
          "200": { "description": "Swagger UI HTML" }
        }
      }
    },
    "/api/doctor": {
      "get": {
        "summary": "Windows Runtime Environment Diagnostics",
        "responses": {
          "200": { "description": "Runtime diagnostics output" }
        }
      }
    },
    "/api/daemon/status": {
      "get": {
        "summary": "Loopback-Only Authenticated Daemon Runtime Status",
        "description": "Returns live daemon lifecycle state, PID, process creation time, instanceId, active WebSocket session count, and held input count. Restricted to loopback callers even when --allow-remote is enabled.",
        "responses": {
          "200": { "description": "Live daemon status JSON" },
          "401": { "description": "Missing or invalid Bearer token" },
          "403": { "description": "Non-loopback caller rejected (urn:terkirdo:error:daemon-stop-forbidden)" }
        }
      }
    },
    "/api/daemon/stop": {
      "post": {
        "summary": "Loopback-Only Authenticated Graceful Daemon Shutdown",
        "description": "Verifies loopback caller, loopback Origin, Content-Type: application/json, and exact instanceId match, marks daemon draining (HTTP 503 + Retry-After: 1 on subsequent calls), flushes 202 Accepted, and executes deterministic ordered teardown.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["instanceId"],
                "properties": {
                  "instanceId": { "type": "string", "description": "Active daemon instanceId from serve.json or GET /api/daemon/status" },
                  "instance_id": { "type": "string", "description": "snake_case alias for instanceId" }
                }
              }
            }
          }
        },
        "responses": {
          "202": { "description": "Shutdown accepted; daemon is draining" },
          "400": { "description": "Malformed JSON or conflicting instanceId/instance_id aliases" },
          "401": { "description": "Missing or invalid Bearer token" },
          "403": { "description": "Non-loopback caller or forbidden Origin (urn:terkirdo:error:daemon-stop-forbidden)" },
          "409": { "description": "InstanceId mismatch (urn:terkirdo:error:daemon-instance-mismatch)" },
          "415": { "description": "Content-Type is not application/json" }
        }
      }
    },
    "/api/apps": {
      "get": {
        "summary": "List Running GUI Applications (Legacy Lines + Structured PID Items)",
        "description": "Returns backward-compatible formatted lines ('apps', 'raw') alongside zero-parsing structured 'items' (pid, target, processName, windowTitle, hwnd) for deterministic PID targeting.",
        "responses": {
          "200": {
            "description": "List of running top-level applications",
            "content": {
              "application/json": {
                "schema": {
                  "type": "object",
                  "required": ["apps", "items", "raw"],
                  "properties": {
                    "apps": { "type": "array", "items": { "type": "string" } },
                    "raw": { "type": "string" },
                    "items": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "required": ["pid", "target", "processName", "windowTitle", "hwnd"],
                        "properties": {
                          "pid": { "type": "integer", "minimum": 1 },
                          "target": { "type": "string", "example": "pid:12345" },
                          "processName": { "type": "string" },
                          "windowTitle": { "type": "string" },
                          "hwnd": { "type": "string", "example": "0x1203A4" }
                        }
                      }
                    }
                  }
                }
              }
            }
          }
        }
      }
    },
    "/api/apps/state": {
      "get": {
        "summary": "Get Application UI & Game Canvas Snapshot by Query PID or App Name",
        "description": "Concatenation-free query-parameter alias for getting an application's window/client bounds, UI Automation tree, cursor state, capture geometry/scale, and Base64 screenshot using ?pid=<id> or ?app=<name>.",
        "parameters": [
          { "name": "pid", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 1 }, "description": "Strict target integer PID from GET /api/apps items[i].pid (recommended)" },
          { "name": "app", "in": "query", "required": false, "schema": { "type": "string" }, "description": "Process name, window title, numeric PID, or strict 'pid:<id>'" },
          { "name": "text_limit", "in": "query", "required": false, "schema": { "type": "string" }, "description": "Max characters (integer or 'max')" },
          { "name": "max_tree_nodes", "in": "query", "required": false, "schema": { "type": "integer", "default": 1200 } },
          { "name": "max_tree_depth", "in": "query", "required": false, "schema": { "type": "integer", "default": 64 } },
          { "name": "include_ax", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "include_screenshot", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "client_only", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "window_placement", "in": "query", "required": false, "schema": { "type": "string", "enum": ["keep", "agent_display", "restore"], "default": "keep" } },
          { "name": "region_x", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_y", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_width", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_height", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "ensure_fresh_after_focus", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "include_cursor", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "draw_cursor", "in": "query", "required": false, "schema": { "type": "boolean" } },
          { "name": "capture_backend", "in": "query", "required": false, "schema": { "type": "string", "enum": ["auto", "wgc", "dxgi", "print_window"], "default": "auto" } },
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["png", "jpg", "jpeg"] } },
          { "name": "max_dimension", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 64 } }
        ],
        "responses": {
          "200": { "description": "Application snapshot JSON" },
          "400": { "description": "Missing/invalid arguments or invalid capture_backend (RFC 7807 ProblemDetails)" },
          "404": { "description": "Application not found (RFC 7807 ProblemDetails)" },
          "409": { "description": "Window minimized (urn:terkirdo:error:window-minimized)" },
          "422": { "description": "Requested capture_backend unsupported on current window/host" }
        }
      }
    },
    "/api/apps/{query}/state": {
      "get": {
        "summary": "Get Application UI & Game Canvas Snapshot",
        "description": "Returns window bounds, client bounds/offset, cursor state, capture geometry/scale, UI Automation tree, and Base64 screenshot.",
        "parameters": [
          { "name": "query", "in": "path", "required": true, "schema": { "type": "string" } },
          { "name": "pid", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 1 } },
          { "name": "text_limit", "in": "query", "required": false, "schema": { "type": "string" } },
          { "name": "max_tree_nodes", "in": "query", "required": false, "schema": { "type": "integer", "default": 1200 } },
          { "name": "max_tree_depth", "in": "query", "required": false, "schema": { "type": "integer", "default": 64 } },
          { "name": "include_ax", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "include_screenshot", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "client_only", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "window_placement", "in": "query", "required": false, "schema": { "type": "string", "enum": ["keep", "agent_display", "restore"], "default": "keep" } },
          { "name": "region_x", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_y", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_width", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_height", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "ensure_fresh_after_focus", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "include_cursor", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "draw_cursor", "in": "query", "required": false, "schema": { "type": "boolean" } },
          { "name": "capture_backend", "in": "query", "required": false, "schema": { "type": "string", "enum": ["auto", "wgc", "dxgi", "print_window"], "default": "auto" } },
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["png", "jpg", "jpeg"] } },
          { "name": "max_dimension", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 64 } }
        ],
        "responses": {
          "200": { "description": "Application snapshot JSON" },
          "400": { "description": "Invalid arguments or capture_backend" },
          "404": { "description": "Application not found" },
          "409": { "description": "Window minimized" },
          "422": { "description": "Unsupported capture_backend" }
        }
      }
    },
    "/api/apps/screenshot": {
      "get": {
        "summary": "Get Raw Window, Client Canvas, or ROI Screenshot by Query PID or App Name",
        "description": "Returns raw image/png or image/jpeg binary stream directly using ?pid=<id> or ?app=<name>, populates CaptureCoordinateBasis, and emits X-Terkirdo-* geometry/backend/cursor headers.",
        "parameters": [
          { "name": "pid", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 1 } },
          { "name": "app", "in": "query", "required": false, "schema": { "type": "string" } },
          { "name": "client_only", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "region_x", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_y", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_width", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_height", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["png", "jpg", "jpeg"] } },
          { "name": "max_dimension", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 64 } },
          { "name": "ensure_fresh_after_focus", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "include_cursor", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "draw_cursor", "in": "query", "required": false, "schema": { "type": "boolean" } },
          { "name": "capture_backend", "in": "query", "required": false, "schema": { "type": "string", "enum": ["auto", "wgc", "dxgi", "print_window"], "default": "auto" } }
        ],
        "responses": {
          "200": {
            "description": "Direct image stream (PNG or JPEG) with X-Terkirdo-* geometry & cursor headers",
            "headers": {
              "X-Terkirdo-Image-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Image-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Scale-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Scale-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Capture-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Coordinate-Space": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Backend": { "schema": { "type": "string" } },
              "X-Terkirdo-Origin-X": { "schema": { "type": "integer" } },
              "X-Terkirdo-Origin-Y": { "schema": { "type": "integer" } },
              "X-Terkirdo-Cursor-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Mode": { "schema": { "type": "string" } }
            },
            "content": {
              "image/png": { "schema": { "type": "string", "format": "binary" } },
              "image/jpeg": { "schema": { "type": "string", "format": "binary" } }
            }
          },
          "400": { "description": "Missing/invalid arguments or capture_backend" },
          "404": { "description": "Application not found or screenshot unavailable" },
          "409": { "description": "Window minimized" },
          "422": { "description": "Unsupported capture_backend" }
        }
      }
    },
    "/api/apps/{query}/screenshot": {
      "get": {
        "summary": "Get Raw Window, Client Canvas, or ROI Screenshot",
        "description": "Returns raw image/png or image/jpeg binary stream directly without Base64 roundtrip, populates CaptureCoordinateBasis, and emits X-Terkirdo-* geometry/backend/cursor headers.",
        "parameters": [
          { "name": "query", "in": "path", "required": true, "schema": { "type": "string" } },
          { "name": "pid", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 1 } },
          { "name": "client_only", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "region_x", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_y", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_width", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "region_height", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["png", "jpg", "jpeg"] } },
          { "name": "max_dimension", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 64 } },
          { "name": "ensure_fresh_after_focus", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "include_cursor", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "draw_cursor", "in": "query", "required": false, "schema": { "type": "boolean" } },
          { "name": "capture_backend", "in": "query", "required": false, "schema": { "type": "string", "enum": ["auto", "wgc", "dxgi", "print_window"], "default": "auto" } }
        ],
        "responses": {
          "200": {
            "description": "Direct image stream (PNG or JPEG) with X-Terkirdo-* geometry & cursor headers",
            "headers": {
              "X-Terkirdo-Image-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Image-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Scale-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Scale-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Capture-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Coordinate-Space": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Backend": { "schema": { "type": "string" } },
              "X-Terkirdo-Origin-X": { "schema": { "type": "integer" } },
              "X-Terkirdo-Origin-Y": { "schema": { "type": "integer" } },
              "X-Terkirdo-Cursor-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Mode": { "schema": { "type": "string" } }
            },
            "content": {
              "image/png": { "schema": { "type": "string", "format": "binary" } },
              "image/jpeg": { "schema": { "type": "string", "format": "binary" } }
            }
          },
          "400": { "description": "Invalid pid, ROI, format, or capture_backend arguments" },
          "404": { "description": "Application not found or screenshot unavailable" },
          "409": { "description": "Window minimized" },
          "422": { "description": "Unsupported capture_backend" }
        }
      }
    },
    "/api/actions/click": {
      "post": {
        "summary": "Perform Mouse Click or Stateful Hold/Release",
        "description": "Click, press down, or release a mouse button by element_index or coordinates (x, y) in any of the 6 coordinate_space modes (window, client, screen, image, normalized, vlm1000).",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "element_index": { "type": "string" },
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "click_count": { "type": "integer", "default": 1 },
                  "mouse_button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                  "button_state": { "type": "string", "enum": ["click", "down", "up"], "default": "click" },
                  "hold_ms": { "type": "integer", "minimum": 0, "maximum": 60000 },
                  "click_method": { "type": "string", "enum": ["auto", "accessibility", "app_post", "stealth", "global", "hardware"], "default": "auto" },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Result snapshot or fast ack after click" },
          "400": { "description": "Invalid click parameters or coordinate out of range" },
          "404": { "description": "Target application/PID not found" },
          "409": { "description": "Stale image geometry or emergency stop" }
        }
      }
    },
    "/api/actions/move-mouse": {
      "post": {
        "summary": "Move Mouse Cursor or Rotate 3D Game Camera",
        "description": "Move cursor to (x, y) in window/client/screen/image/normalized/vlm1000 space or send pure RawInput relative motion (delta_x, delta_y).",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "delta_x": { "type": "number" },
                  "delta_y": { "type": "number" },
                  "steps": { "type": "integer", "minimum": 1, "maximum": 240, "default": 1 },
                  "duration_ms": { "type": "integer", "minimum": 0, "maximum": 5000, "default": 0 },
                  "method": { "type": "string", "enum": ["hardware", "global", "auto", "stealth", "app_post"] },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": true }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Mouse movement executed" },
          "400": { "description": "Invalid movement parameters" },
          "404": { "description": "Target application/PID not found" },
          "409": { "description": "Stale image geometry" }
        }
      }
    },
    "/api/actions/trajectory": {
      "post": {
        "summary": "Play Continuous 60Hz-120Hz Monotonic QPC Cursor Trajectory",
        "description": "Executes 1..2400 timed waypoints scheduled against a monotonic QPC epoch with 0.0ms cumulative drift and automatic hold_button release safety.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["waypoints"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "waypoints": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 2400,
                    "items": { "type": "object" }
                  },
                  "interval_ms": { "type": "number", "minimum": 0, "maximum": 5000, "default": 16.6667 },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "method": { "type": "string", "enum": ["hardware", "global", "stealth", "app_post", "auto"], "default": "hardware" },
                  "mouse_button": { "type": "string", "enum": ["left", "right", "middle"], "default": "left" },
                  "hold_button": { "type": "boolean", "default": false },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": true }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Trajectory execution metrics including maxDriftMs" },
          "400": { "description": "Invalid trajectory parameters" },
          "404": { "description": "Target application/PID not found" },
          "409": { "description": "Stale image geometry" }
        }
      }
    },
    "/api/actions/timeslices": {
      "post": {
        "summary": "Execute Stateful QPC-Scheduled Multi-Input Timeslices (Set-Diff, FocusInterlock & PanicBrake)",
        "description": "Executes 1..600 fixed/variable-cadence slices (8..1000ms per slice, <= 30s batch cap) with Set-Diff hold continuity, intra-slice tap pulses, zero-remainder SplitEvenly 3D deltas, 6-value coordinate_space, non-blocking post-ActionLock handoff_grace_ms, PID-aware FocusInterlock, ensure_fresh_after_focus, and Ctrl+F12 PanicBrake safety.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["slices"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "method": { "type": "string", "enum": ["hardware", "global", "stealth", "app_post", "auto"], "default": "hardware" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "slice_ms": { "type": "number", "minimum": 8.0, "maximum": 1000.0, "default": 33.3333 },
                  "tap_ms": { "type": "number" },
                  "total_delta_x": { "type": "number" },
                  "total_delta_y": { "type": "number" },
                  "focus_policy": { "type": "string", "enum": ["abort", "pause_and_resume"], "default": "abort" },
                  "focus_timeout_ms": { "type": "integer", "minimum": 100, "maximum": 30000, "default": 5000 },
                  "allow_same_pid": { "type": "boolean", "default": true },
                  "ensure_fresh_after_focus": { "type": "boolean", "default": false },
                  "handoff_grace_ms": { "type": "integer", "minimum": 0, "maximum": 2000, "default": 100 },
                  "handoff_release_keys": { "type": "array", "items": { "type": "string" } },
                  "skip_snapshot": { "type": "boolean", "default": true },
                  "slices": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 600,
                    "items": { "type": "object" }
                  }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Completed TimesliceBatchResult JSON" },
          "400": { "description": "RFC 7807 ProblemDetails (invalid-slice-bounds, reserved-chord, unsupported-with-mode, conflicting-pointer-fields, invalid-key-token)" },
          "404": { "description": "Target application/PID not found" },
          "408": { "description": "ActionLock acquisition timeout (35000ms)" },
          "409": { "description": "Runtime interruption TimesliceBatchResult or stale image geometry" }
        }
      }
    },
    "/ws/control": {
      "get": {
        "summary": "Real-Time Full-Duplex WebSocket Control, TKIN v1 Binary Input & TKRF Binary Frame Stream",
        "description": "RFC 6455 full-duplex WebSocket endpoint supporting JSON control commands, 32-byte TKIN v1 (<IBBHIiihBB6BH, magic 0x4E494B54) zero-alloc binary input frames, Ctrl+F12 emergency_stopped broadcast events, atomic single-agent takeover (Close 4001), CSWSH Origin protection, and 32-byte TKRF (<IBBHIHHQii) binary frame streaming.",
        "responses": {
          "101": { "description": "Switching Protocols to full-duplex WebSocket" },
          "400": { "description": "Query token forbidden or missing WebSocket upgrade header" },
          "401": { "description": "Missing or invalid Bearer / X-Terkirdo-Token header" },
          "403": { "description": "Untrusted or null Origin header (CSWSH defense)" }
        }
      }
    },
    "/api/vision/cursor": {
      "get": {
        "summary": "Get Real-Time Mouse Cursor State (Tool #26)",
        "description": "Returns live cursor screen position, visibility, suppression, cursor shape, hotspot, ClipCursor bounds, mode (ui/fps_relative/hidden), and projected coordinates in window, client, screen, image, normalized, or vlm1000 space.",
        "parameters": [
          { "name": "app", "in": "query", "required": false, "schema": { "type": "string" } },
          { "name": "pid", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 1 } },
          { "name": "display", "in": "query", "required": false, "schema": { "type": "string" } },
          { "name": "coordinate_space", "in": "query", "required": false, "schema": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] } }
        ],
        "responses": {
          "200": { "description": "CursorState JSON" },
          "400": { "description": "Invalid coordinate_space, pid, or conflicting alias" },
          "404": { "description": "Target application/PID or display not found" }
        }
      }
    },
    "/api/vision/probe": {
      "post": {
        "summary": "Sub-Millisecond UIA-Less Pixel, FNV-1a Region Hash & Centroid Sensor",
        "description": "Captures a single tight bounding box without PNG/JPEG/Base64 encoding and computes RGB point matches, 64-bit FNV-1a region hashes, color match ratios, matching-pixel center-of-mass (centroidX, centroidY), and optional live cursor state.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "display": { "type": "string", "default": "1" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "include_cursor": { "type": "boolean", "default": true },
                  "points": {
                    "type": "array",
                    "maxItems": 256,
                    "items": { "type": "object" }
                  },
                  "regions": {
                    "type": "array",
                    "maxItems": 32,
                    "items": { "type": "object" }
                  },
                  "ensure_fresh_after_focus": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "VisionProbeResult with points, regions, fnv1aHash, centroidX/centroidY, and optional cursor" },
          "400": { "description": "Invalid probe parameters" },
          "404": { "description": "Target application/PID or display not found" },
          "409": { "description": "Stale image geometry" }
        }
      }
    },
    "/api/vision/wait": {
      "post": {
        "summary": "120Hz Low-Level Pixel/Hash/Centroid Reflex & Sub-2ms In-Process Reaction",
        "description": "Polls low-level pixel/region signals outside ActionLock at up to 240Hz (120Hz default) with initial-hash delta detection, consecutive_hits noise rejection, and optional <2ms in-process on_match reaction supporting @centroid / @centroid:<label> moving-target coordinates.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "display": { "type": "string", "default": "1" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "points": { "type": "array", "maxItems": 256, "items": { "type": "object" } },
                  "regions": { "type": "array", "maxItems": 32, "items": { "type": "object" } },
                  "poll_hz": { "type": "integer", "minimum": 1, "maximum": 240, "default": 120 },
                  "timeout_ms": { "type": "integer", "minimum": 10, "maximum": 60000, "default": 5000 },
                  "match_mode": { "type": "string", "enum": ["all", "any"], "default": "all" },
                  "consecutive_hits": { "type": "integer", "minimum": 1, "maximum": 10, "default": 1 },
                  "on_match": { "type": "object" }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "VisionWaitResult (both match and normal timeout return 200 OK)" },
          "400": { "description": "Invalid wait_for predicate or reaction parameters" },
          "404": { "description": "Target application/PID or display not found" },
          "409": { "description": "Stale image geometry" },
          "429": { "description": "Maximum concurrent wait_for limit exceeded" }
        }
      }
    },
    "/api/vision/shared-frame": {
      "get": {
        "summary": "Get Zero-Copy Shared Memory Frame Ring Status (TKSM)",
        "description": "Returns current status, Local\\TerkirdoFrame_<hex> mapping name, dimensions, MaxSlotBytes, and published frame count for local Python mmap / C# consumers.",
        "responses": {
          "200": { "description": "SharedFrameStatusResult JSON" },
          "403": { "description": "Non-loopback caller rejected" }
        }
      }
    },
    "/api/vision/shared-frame/start": {
      "post": {
        "summary": "Start Zero-Copy Shared Memory Frame Publisher (64-Byte TKSM Seqlock Double-Buffer)",
        "description": "Allocates Local\\TerkirdoFrame_<32hex> pagefile shared memory with a 64-byte TKSM (<IHHQQQQIIHHBBHQ) Seqlock + Double-Buffer header for <0.05ms zero-copy BGRA32 reads.",
        "requestBody": {
          "required": false,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "display": { "type": "string" },
                  "client_only": { "type": "boolean", "default": true },
                  "region_x": { "type": "number" },
                  "region_y": { "type": "number" },
                  "region_width": { "type": "number" },
                  "region_height": { "type": "number" },
                  "max_fps": { "type": "integer", "minimum": 1, "maximum": 240, "default": 60 },
                  "only_on_change": { "type": "boolean", "default": true },
                  "owner_pid": { "type": "integer", "minimum": 1 }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Started SharedFrameStatusResult with mapName" },
          "400": { "description": "Invalid parameters" },
          "403": { "description": "Non-loopback caller rejected" },
          "404": { "description": "Target application/PID or display not found" }
        }
      }
    },
    "/api/vision/shared-frame/stop": {
      "post": {
        "summary": "Stop Zero-Copy Shared Memory Frame Publisher",
        "description": "Drains the publisher task, marks TKSM Flags |= 0x04 (Closed), and safely unmaps and disposes the MemoryMappedFile.",
        "responses": {
          "200": { "description": "Stopped SharedFrameStatusResult" },
          "403": { "description": "Non-loopback caller rejected" }
        }
      }
    },
    "/api/actions/secondary": {
      "post": {
        "summary": "Perform Secondary Action",
        "description": "Invoke a secondary UI Automation pattern action exposed by an element (Invoke, Toggle, Select, Expand, Collapse, ScrollIntoView, SetFocus).",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["element_index", "action"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "element_index": { "type": "string" },
                  "action": { "type": "string" },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Action executed" }
        }
      }
    },
    "/api/actions/scroll": {
      "post": {
        "summary": "Scroll Element or Window/Client Coordinates",
        "description": "Scroll an accessibility element by element_index or wheel-scroll at coordinates (x, y) via UIA, app_post, or hardware SendInput.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["direction"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "direction": { "type": "string", "enum": ["up", "down", "left", "right"] },
                  "element_index": { "type": "string" },
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "pages": { "type": "number", "default": 1 },
                  "scroll_method": { "type": "string", "enum": ["auto", "app_post", "stealth", "global", "hardware"], "default": "auto" },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Scroll executed" },
          "400": { "description": "Invalid scroll parameters" },
          "409": { "description": "Stale image geometry" }
        }
      }
    },
    "/api/actions/drag": {
      "post": {
        "summary": "Drag and Drop",
        "description": "Perform background app_post or smooth physical hardware/stealth SendInput drag.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["from_x", "from_y", "to_x", "to_y"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "from_x": { "type": "number" },
                  "from_y": { "type": "number" },
                  "to_x": { "type": "number" },
                  "to_y": { "type": "number" },
                  "coordinate_space": { "type": "string", "enum": ["window", "client", "screen", "image", "normalized", "vlm1000"] },
                  "image_width": { "type": "integer", "minimum": 1 },
                  "image_height": { "type": "integer", "minimum": 1 },
                  "duration_ms": { "type": "integer", "minimum": 0, "maximum": 10000, "default": 80 },
                  "drag_method": { "type": "string", "enum": ["auto", "app_post", "stealth", "global", "hardware"], "default": "auto" },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Drag executed" },
          "409": { "description": "Stale image geometry" }
        }
      }
    },
    "/api/actions/type": {
      "post": {
        "summary": "Type Literal Text",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["text"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "text": { "type": "string" },
                  "key_method": { "type": "string", "enum": ["auto", "app_post", "stealth", "global", "hardware"], "default": "auto" },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Text typed" }
        }
      }
    },
    "/api/actions/press-key": {
      "post": {
        "summary": "Press, Hold, or Release Keyboard Key",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["key"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "key": { "type": "string" },
                  "key_method": { "type": "string", "enum": ["auto", "app_post", "stealth", "global", "hardware"], "default": "auto" },
                  "key_state": { "type": "string", "enum": ["tap", "down", "up"], "default": "tap" },
                  "action": { "type": "string", "enum": ["tap", "down", "up"] },
                  "hold_ms": { "type": "integer", "minimum": 0, "maximum": 60000 },
                  "repeat": { "type": "integer", "minimum": 1, "maximum": 100, "default": 1 },
                  "repeat_interval_ms": { "type": "integer", "minimum": 0, "maximum": 5000, "default": 15 },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Key action executed" },
          "400": { "description": "Invalid key parameters" }
        }
      }
    },
    "/api/actions/batch": {
      "post": {
        "summary": "Execute In-Process Macro / Combo Sequence",
        "description": "Execute 1..200 input/wait steps inside a single ActionLock with zero HTTP roundtrip overhead and automatic release-on-error safety.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["steps"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "steps": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 200,
                    "items": { "type": "object" }
                  },
                  "stop_on_error": { "type": "boolean", "default": true },
                  "release_on_error": { "type": "boolean", "default": true },
                  "humanize": { "oneOf": [ { "type": "boolean" }, { "type": "string", "enum": ["none", "subtle", "natural", "fast"] } ] },
                  "skip_snapshot": { "type": "boolean", "default": true }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Batch execution summary" },
          "400": { "description": "Batch step validation or execution failure" }
        }
      }
    },
    "/api/actions/release-inputs": {
      "post": {
        "summary": "Panic-Release All Held Keys and Mouse Buttons",
        "description": "Immediately releases all tracked hardware/background keys, mouse buttons, and stuck modifiers.",
        "responses": {
          "200": { "description": "Summary of released keys and mouse buttons" }
        }
      }
    },
    "/api/actions/set-value": {
      "post": {
        "summary": "Set Element Value via UI Automation",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["element_index", "value"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "element_index": { "type": "string" },
                  "value": { "type": "string" },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Value set" }
        }
      }
    },
    "/api/actions/query": {
      "post": {
        "summary": "Targeted Accessibility Query",
        "description": "Search an application's accessibility tree by text and/or role without capturing a full screenshot.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "text": { "type": "string" },
                  "role": { "type": "string" },
                  "exact": { "type": "boolean", "default": false },
                  "limit": { "type": "integer", "minimum": 1, "maximum": 100, "default": 20 },
                  "max_nodes": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 },
                  "window_id": { "type": "integer", "minimum": 1 }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Matching elements with session-scoped element_index" },
          "400": { "description": "Invalid query arguments" }
        }
      }
    },
    "/api/actions/select-text": {
      "post": {
        "summary": "Select Text or Position Cursor",
        "description": "Select text or place cursor before/after matched text with optional prefix/suffix disambiguation.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["element_index", "text"],
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer", "minimum": 1 },
                  "element_index": { "type": "string" },
                  "text": { "type": "string" },
                  "prefix": { "type": "string" },
                  "suffix": { "type": "string" },
                  "selection": { "type": "string", "enum": ["text", "cursor_before", "cursor_after"], "default": "text" },
                  "skip_snapshot": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Text selected" }
        }
      }
    },
    "/api/clipboard": {
      "get": {
        "summary": "Get Clipboard Content",
        "description": "Read text or image data from the Windows clipboard.",
        "parameters": [
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["text", "image", "all"], "default": "text" } }
        ],
        "responses": {
          "200": { "description": "Clipboard content JSON" },
          "423": { "description": "Clipboard locked by another process" }
        }
      },
      "post": {
        "summary": "Set Clipboard Content",
        "description": "Write text or image data to clipboard, with optional automatic paste (Ctrl+V).",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "text": { "type": "string" },
                  "image_base64": { "type": "string" },
                  "paste": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Write result" },
          "423": { "description": "Clipboard locked" }
        }
      }
    },
    "/api/windows/manage": {
      "post": {
        "summary": "Manage Application Window by JSON Body PID or App Name",
        "description": "Concatenation-free JSON body alias performing focus, minimize, maximize, restore, move, or resize on target window using {\"pid\": 12345} or {\"app\": \"...\"}.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["action"],
                "properties": {
                  "pid": { "type": "integer", "minimum": 1 },
                  "app": { "type": "string" },
                  "action": { "type": "string", "enum": ["focus", "minimize", "maximize", "restore", "move", "resize"] },
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "width": { "type": "number" },
                  "height": { "type": "number" },
                  "ensure_fresh_after_focus": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Window bounds and state after manipulation" },
          "400": { "description": "Missing/invalid target PID or window action arguments" },
          "404": { "description": "Application not found" }
        }
      }
    },
    "/api/windows/{app}/manage": {
      "post": {
        "summary": "Manage Application Window",
        "description": "Perform focus, minimize, maximize, restore, move, or resize on target window.",
        "parameters": [
          { "name": "app", "in": "path", "required": true, "schema": { "type": "string" } }
        ],
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["action"],
                "properties": {
                  "pid": { "type": "integer" },
                  "action": { "type": "string", "enum": ["focus", "minimize", "maximize", "restore", "move", "resize"] },
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "width": { "type": "number" },
                  "height": { "type": "number" },
                  "ensure_fresh_after_focus": { "type": "boolean", "default": false }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Window bounds and state after manipulation" },
          "404": { "description": "Application not found" }
        }
      }
    },
    "/api/screens": {
      "get": {
        "summary": "List Displays & Monitors",
        "description": "Enumerate connected physical and virtual display monitors.",
        "responses": {
          "200": { "description": "List of displays" }
        }
      }
    },
    "/api/screens/screenshot": {
      "get": {
        "summary": "Multi-Monitor or ROI Screenshot",
        "description": "Capture the full virtual desktop, a specific display, or an ultra-fast ROI sub-rectangle (x, y, width, height) with zero-Base64 raw streaming and X-Terkirdo-* headers.",
        "parameters": [
          { "name": "display", "in": "query", "required": false, "schema": { "type": "string", "default": "all" } },
          { "name": "raw", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "x", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "y", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "width", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "height", "in": "query", "required": false, "schema": { "type": "number" } },
          { "name": "format", "in": "query", "required": false, "schema": { "type": "string", "enum": ["png", "jpg", "jpeg"] } },
          { "name": "max_dimension", "in": "query", "required": false, "schema": { "type": "integer", "minimum": 64 } },
          { "name": "ensure_fresh_after_focus", "in": "query", "required": false, "schema": { "type": "boolean", "default": false } },
          { "name": "include_cursor", "in": "query", "required": false, "schema": { "type": "boolean", "default": true } },
          { "name": "draw_cursor", "in": "query", "required": false, "schema": { "type": "boolean" } },
          { "name": "capture_backend", "in": "query", "required": false, "schema": { "type": "string", "enum": ["auto", "wgc", "dxgi", "print_window"], "default": "auto" } }
        ],
        "responses": {
          "200": {
            "description": "Screen snapshot JSON or raw image/png or image/jpeg binary stream with X-Terkirdo-* headers",
            "headers": {
              "X-Terkirdo-Image-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Image-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Scale-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Scale-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Width": { "schema": { "type": "integer" } },
              "X-Terkirdo-Capture-Height": { "schema": { "type": "integer" } },
              "X-Terkirdo-Coordinate-Space": { "schema": { "type": "string" } },
              "X-Terkirdo-Capture-Backend": { "schema": { "type": "string" } },
              "X-Terkirdo-Origin-X": { "schema": { "type": "integer" } },
              "X-Terkirdo-Origin-Y": { "schema": { "type": "integer" } },
              "X-Terkirdo-Cursor-X": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Y": { "schema": { "type": "string" } },
              "X-Terkirdo-Cursor-Mode": { "schema": { "type": "string" } }
            }
          },
          "400": { "description": "Invalid ROI, format, or capture_backend arguments" },
          "404": { "description": "Display not found" },
          "422": { "description": "Unsupported capture_backend" }
        }
      }
    },
    "/api/processes/launch": {
      "post": {
        "summary": "Launch Process Safely",
        "description": "Start an application without invoking shell command interpreters.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["path"],
                "properties": {
                  "path": { "type": "string" },
                  "args": { "type": "string" },
                  "working_dir": { "type": "string" }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Launched process info" }
        }
      }
    },
    "/api/processes/close": {
      "post": {
        "summary": "Close Process Gracefully",
        "description": "Send WM_CLOSE and wait for graceful termination, with timeout fallback to force kill.",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "properties": {
                  "app": { "type": "string" },
                  "pid": { "type": "integer" },
                  "force": { "type": "boolean", "default": false },
                  "timeout_ms": { "type": "integer", "default": 3000 }
                }
              }
            }
          }
        },
        "responses": {
          "200": { "description": "Termination status" },
          "404": { "description": "Process not found" }
        }
      }
    }
  }
}
""";
    }

    public static string GetSwaggerHtml()
    {
        return """
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>TerkirdoComputer REST API - Swagger UI</title>
  <link rel="stylesheet" href="https://unpkg.com/swagger-ui-dist@5.11.0/swagger-ui.css" />
  <style>
    body { margin: 0; background: #fafafa; font-family: sans-serif; }
    .topbar { background-color: #1b1b1b !important; }
    .swagger-ui .topbar .topbar-wrapper { padding: 8px 0; }
    .swagger-ui .topbar a { color: #f472b6 !important; font-weight: bold; font-size: 1.2rem; text-decoration: none; }
  </style>
</head>
<body>
  <div id="swagger-ui"></div>
  <script src="https://unpkg.com/swagger-ui-dist@5.11.0/swagger-ui-bundle.js"></script>
  <script src="https://unpkg.com/swagger-ui-dist@5.11.0/swagger-ui-standalone-preset.js"></script>
  <script>
    window.onload = () => {
      window.ui = SwaggerUIBundle({
        url: '/openapi.json',
        dom_id: '#swagger-ui',
        presets: [
          SwaggerUIBundle.presets.apis,
          SwaggerUIStandalonePreset
        ],
        layout: "StandaloneLayout",
        persistAuthorization: true
      });
    };
  </script>
</body>
</html>
""";
    }
}
