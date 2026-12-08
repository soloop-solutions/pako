import { readFileSync } from "node:fs";
import path from "node:path";
import { ApiException } from "@pako/shared";
import { describe, expect, it } from "vitest";
import { isSefKeyUnreadable } from "./sefKeyUnreadable";

const resources = path.resolve(__dirname, "../../../../../backend/Pako.Api/Resources");

function resxValue(file: string, key: string): string {
  const xml = readFileSync(path.join(resources, file), "utf8");
  const match = new RegExp(`<data name="${key}"[^>]*>\\s*<value>([\\s\\S]*?)</value>`).exec(xml);
  if (!match) throw new Error(`${key} not found in ${file}`);
  return match[1]!
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, "&");
}

describe("isSefKeyUnreadable", () => {
  it.each(["ErrorMessages.resx", "ErrorMessages.sq.resx"])("recognises the backend PosSefKeyUnreadable text in %s", (file) => {
    const text = resxValue(file, "PosSefKeyUnreadable");
    expect(isSefKeyUnreadable(new ApiException("Conflict", 409, JSON.stringify(text), {}, null))).toBe(true);
  });

  it("ignores another 409 text", () => {
    const text = resxValue("ErrorMessages.resx", "PosSefClockRejected");
    expect(isSefKeyUnreadable(new ApiException("Conflict", 409, JSON.stringify(text), {}, null))).toBe(false);
  });
});
