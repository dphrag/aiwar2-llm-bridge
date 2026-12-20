#!/usr/bin/env python3
"""Send one request to the LLMBridge mod and pretty-print the reply.

  tools/bridge.py status
  tools/bridge.py get_state
  tools/bridge.py get_planet planet=12        (or planet=Name)
  tools/bridge.py get_fleet fleet=3
  tools/bridge.py --raw get_state             compact JSON (to measure size)
"""
import json, os, socket, sys

def main():
    args = sys.argv[1:]
    raw = "--raw" in args
    args = [a for a in args if a != "--raw"]
    if not args:
        print(__doc__); sys.exit(2)
    req = {"id": 1, "op": args[0]}
    for kv in args[1:]:
        k, _, v = kv.partition("=")
        try: req[k] = json.loads(v)
        except ValueError: req[k] = v
    port = int(os.environ.get("LLMBRIDGE_PORT", "47823"))
    with socket.create_connection(("127.0.0.1", port), timeout=10) as s:
        s.sendall((json.dumps(req) + "\n").encode())
        buf = b""
        while not buf.endswith(b"\n"):
            chunk = s.recv(65536)
            if not chunk: break
            buf += chunk
    line = buf.decode().strip()
    if raw:
        print(line); print(f"[{len(line)} bytes]", file=sys.stderr)
    else:
        print(json.dumps(json.loads(line), indent=2, ensure_ascii=False))

if __name__ == "__main__":
    main()
