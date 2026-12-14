import { afterEach, describe, expect, it, vi } from "vitest";
import { isServerReachable } from "@/hooks/useOnlineStatus";

const desktopBridge = {
  isDesktop: true,
  backupNow: () => undefined, listBackups: () => undefined, restoreFromFile: () => undefined,
  chooseBackupDir: () => undefined, getBackupSettings: () => undefined, openLogFolder: () => undefined,
};

afterEach(() => {
  vi.restoreAllMocks();
  delete (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
});

describe("isServerReachable", () => {
  it("follows the browser's connection in the web app", () => {
    vi.spyOn(navigator, "onLine", "get").mockReturnValue(false);
    expect(isServerReachable()).toBe(false);
  });

  it("stays reachable in the desktop app with no internet: the server and Sef.Local run on this PC", () => {
    (window as unknown as { pakoDesktop?: unknown }).pakoDesktop = desktopBridge;
    vi.spyOn(navigator, "onLine", "get").mockReturnValue(false);
    expect(isServerReachable()).toBe(true);
  });
});
