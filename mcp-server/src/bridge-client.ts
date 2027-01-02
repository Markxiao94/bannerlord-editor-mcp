import type { AppConfig } from "./config.js";

export interface BridgeResponse<T = unknown> {
  ok: boolean;
  data?: T;
  error?: string;
  errorCode?: string;
}

export interface BridgeHealthData {
  bridgeVersion: string;
  tickCount: number;
  isEditModeOn: boolean;
  editModeEnabled: boolean;
  isEditorMissionOn: boolean;
  hasActiveScene: boolean;
  sceneSource: string;
  sceneName?: string;
  modulePath?: string;
  rootEntityCount: number;
  timeOfDay: number;
  cameraPosition?: { x: number; y: number; z: number };
}

export class BridgeUnavailableError extends Error {
  constructor(url: string, detail: string) {
    super(
      `无法连接到骑砍2编辑器实时桥接服务 (${url}): ${detail}\n` +
        `请确认：\n` +
        `1. 已在 Bannerlord Modding Kit 启动器中勾选启用 "Bannerlord Editor MCP Bridge" (BannerlordEditorBridge) 模块并进入编辑器；\n` +
        `2. 或改用离线 xscene_* / search_prefabs / mod_* 工具直接编辑 scene.xscene 与 Mod 文件。`
    );
    this.name = "BridgeUnavailableError";
  }
}

export class BridgeClient {
  constructor(private readonly config: AppConfig) {}

  async checkHealth(): Promise<{ connected: boolean; health?: BridgeHealthData; error?: string }> {
    try {
      const data = await this.request<BridgeHealthData>("GET", "/health");
      return { connected: true, health: data };
    } catch (err) {
      return {
        connected: false,
        error: err instanceof Error ? err.message : String(err),
      };
    }
  }

  async post<T = unknown>(endpoint: string, body: Record<string, unknown> = {}): Promise<T> {
    return this.request<T>("POST", endpoint, body);
  }

  private async request<T>(
    method: "GET" | "POST",
    endpoint: string,
    body?: Record<string, unknown>
  ): Promise<T> {
    const url = `${this.config.bridgeUrl}${endpoint}`;
    const controller = new AbortController();
    const timeoutMs =
      endpoint === "/scene/prt/save-local"
        ? Math.max(135000, this.config.bridgeTimeoutMs)
        : endpoint === "/assets/animation_preview"
          ? Math.max(60000, this.config.bridgeTimeoutMs)
          : this.config.bridgeTimeoutMs;
    const timer = setTimeout(() => controller.abort(), timeoutMs);

    try {
      const res = await fetch(url, {
        method,
        headers: method === "POST" ? { "Content-Type": "application/json; charset=utf-8" } : undefined,
        body: method === "POST" ? JSON.stringify(body ?? {}) : undefined,
        signal: controller.signal,
      });

      const text = await res.text();
      let parsed: BridgeResponse<T>;
      try {
        parsed = JSON.parse(text) as BridgeResponse<T>;
      } catch {
        throw new Error(`Bridge returned non-JSON response (HTTP ${res.status}): ${text.slice(0, 300)}`);
      }

      if (!parsed.ok) {
        const code = parsed.errorCode ? `[${parsed.errorCode}] ` : "";
        throw new Error(`${code}${parsed.error || `Bridge error (HTTP ${res.status})`}`);
      }

      return parsed.data as T;
    } catch (err) {
      if (err instanceof Error) {
        const msg = err.message || String(err);
        if (
          err.name === "AbortError" ||
          msg.includes("fetch failed") ||
          msg.includes("ECONNREFUSED") ||
          msg.includes("ENOTFOUND")
        ) {
          throw new BridgeUnavailableError(url, msg);
        }
      }
      throw err;
    } finally {
      clearTimeout(timer);
    }
  }
}
