import { afterEach, describe, expect, it, vi } from "vitest";
import { printElement, whenReady } from "@/lib/print";

afterEach(() => {
  vi.useRealTimers();
  document.body.innerHTML = "";
});

describe("whenReady", () => {
  it("waits for an image to load before resolving", async () => {
    const doc = document.implementation.createHTMLDocument("p");
    const img = doc.createElement("img");
    Object.defineProperty(img, "complete", { value: false });
    doc.body.appendChild(img);
    let resolved = false;
    const ready = whenReady(doc).then(() => { resolved = true; });
    await new Promise((r) => setTimeout(r, 100));
    expect(resolved).toBe(false);
    img.dispatchEvent(new Event("load"));
    await ready;
    expect(resolved).toBe(true);
  });

  it("gives up waiting after a few seconds", async () => {
    vi.useFakeTimers();
    const doc = document.implementation.createHTMLDocument("p");
    const img = doc.createElement("img");
    Object.defineProperty(img, "complete", { value: false });
    doc.body.appendChild(img);
    const ready = whenReady(doc);
    await vi.advanceTimersByTimeAsync(3100);
    await expect(ready).resolves.toBeUndefined();
  });
});

describe("printElement", () => {
  it("prints from an off-screen frame with a real size, not a 0×0 one", () => {
    const el = document.createElement("div");
    el.textContent = "coupon";
    printElement(el);
    const iframe = document.querySelector("iframe")!;
    expect(iframe.style.width).toBe("210mm");
    expect(iframe.style.height).toBe("297mm");
    expect(iframe.style.left).toBe("-10000px");
  });
});
