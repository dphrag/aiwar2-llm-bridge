// TCP client for the LLMBridge mod: newline-delimited JSON on 127.0.0.1 only.
import net from "node:net";

export const HOST = "127.0.0.1"; // deliberately not configurable: the bridge is localhost-only

export interface BridgeError { code: string; message: string }
export interface BridgeReply {
  id: number;
  ok: boolean;
  op: string;
  result?: any;
  error?: BridgeError;
  game_second?: number;
  ms?: number;
}

interface Pending {
  resolve: (r: BridgeReply) => void;
  reject: (e: Error) => void;
  timer: NodeJS.Timeout;
}

export class BridgeClient {
  private socket: net.Socket | null = null;
  private connecting: Promise<net.Socket> | null = null;
  private buffer = "";
  private nextId = 1;
  private pending = new Map<number, Pending>();

  constructor(readonly port: number) {}

  private connect(): Promise<net.Socket> {
    if (this.socket && !this.socket.destroyed) return Promise.resolve(this.socket);
    if (this.connecting) return this.connecting;
    this.connecting = new Promise<net.Socket>((resolve, reject) => {
      const s = net.createConnection({ host: HOST, port: this.port });
      s.setEncoding("utf8");
      s.setNoDelay(true);
      const fail = (err: Error) => {
        this.connecting = null;
        s.destroy();
        reject(new Error(
          `can't reach the LLMBridge mod on ${HOST}:${this.port} (${err.message}). ` +
          `Is AI War 2 running with the LLM Bridge mod enabled, and the port in its settings ${this.port}?`));
      };
      s.once("error", fail);
      s.once("connect", () => {
        s.off("error", fail);
        this.connecting = null;
        this.socket = s;
        this.buffer = "";
        s.on("data", (chunk: string) => this.onData(chunk));
        s.on("error", () => { /* handled by close */ });
        s.on("close", () => this.onClose());
        resolve(s);
      });
    });
    return this.connecting;
  }

  private onData(chunk: string) {
    this.buffer += chunk;
    let nl: number;
    while ((nl = this.buffer.indexOf("\n")) >= 0) {
      const line = this.buffer.slice(0, nl).trim();
      this.buffer = this.buffer.slice(nl + 1);
      if (!line) continue;
      let reply: BridgeReply;
      try { reply = JSON.parse(line); } catch { continue; }
      const p = typeof reply.id === "number" ? this.pending.get(reply.id) : undefined;
      if (!p) continue; // e.g. "too_many_clients" with id null
      this.pending.delete(reply.id);
      clearTimeout(p.timer);
      p.resolve(reply);
    }
  }

  private onClose() {
    this.socket = null;
    for (const [id, p] of this.pending) {
      clearTimeout(p.timer);
      p.reject(new Error("the game closed the connection (game quit, mod disabled, or port changed)"));
      this.pending.delete(id);
    }
  }

  async request(op: string, args: Record<string, unknown> = {}, timeoutMs = 15000): Promise<BridgeReply> {
    const s = await this.connect();
    const id = this.nextId++;
    const line = JSON.stringify({ ...args, id, op }) + "\n";
    return new Promise<BridgeReply>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`no reply from the game for '${op}' within ${Math.round(timeoutMs / 1000)} s (is the game window frozen or loading?)`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      s.write(line, (err) => {
        if (err) {
          this.pending.delete(id);
          clearTimeout(timer);
          reject(err);
        }
      });
    });
  }

  close() { this.socket?.destroy(); }
}
