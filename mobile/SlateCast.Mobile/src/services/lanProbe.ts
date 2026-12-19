export interface HealthCheckResult {
  online: boolean;
  turnConfigured: boolean;
  activeRooms: number;
  latencyMs: number;
}

export async function probeServerHealth(baseUrl: string, timeoutMs = 3500): Promise<HealthCheckResult> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  const start = Date.now();
  try {
    const clean = baseUrl.replace(/\/+$/, '');
    const res = await fetch(`${clean}/health`, {
      method: 'GET',
      signal: controller.signal,
      headers: { Accept: 'application/json' },
    });
    const latencyMs = Date.now() - start;
    if (!res.ok) {
      return { online: false, turnConfigured: false, activeRooms: 0, latencyMs };
    }
    const data = await res.json();
    return {
      online: true,
      turnConfigured: Boolean(data?.turnConfigured),
      activeRooms: Number(data?.activeRooms || 0),
      latencyMs,
    };
  } catch {
    return { online: false, turnConfigured: false, activeRooms: 0, latencyMs: 0 };
  } finally {
    clearTimeout(timer);
  }
}
