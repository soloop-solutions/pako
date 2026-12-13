import { createIntl } from "react-intl";
import { describe, expect, it } from "vitest";

import { en, sq } from "@/i18n/messages";
import { formatUnsentAge, isPairingCodeValid, isUnsentOverdue, normalizePairingCode, UNSENT_WARNING_MS } from "@/lib/desktopSync";

const NOW = Date.parse("2026-12-09T12:00:00Z");
const ago = (ms: number) => new Date(NOW - ms).toISOString();

describe("normalizePairingCode", () => {
  it("strips separators and upper-cases", () => {
    expect(normalizePairingCode(" ab-cd 23 45 ")).toBe("ABCD2345");
  });

  it("maps O to 0 and I, L to 1", () => {
    expect(normalizePairingCode("o")).toBe("0");
    expect(normalizePairingCode("I")).toBe("1");
    expect(normalizePairingCode("i")).toBe("1");
    expect(normalizePairingCode("L")).toBe("1");
    expect(normalizePairingCode("l")).toBe("1");
    expect(normalizePairingCode("ab-cd 2o4l")).toBe("ABCD2041");
    expect(isPairingCodeValid(normalizePairingCode("ab-cd 2o4l"))).toBe(true);
  });
});

describe("isUnsentOverdue", () => {
  it("does not warn at exactly one hour, warns one second later", () => {
    expect(isUnsentOverdue(ago(UNSENT_WARNING_MS), NOW)).toBe(false);
    expect(isUnsentOverdue(ago(UNSENT_WARNING_MS + 1000), NOW)).toBe(true);
  });
});

describe("formatUnsentAge", () => {
  const english = createIntl({ locale: "en", messages: en });
  const albanian = createIntl({ locale: "sq", messages: sq });

  it("formats in English", () => {
    expect(formatUnsentAge(undefined, english, NOW)).toBe("");
    expect(formatUnsentAge(ago(30_000), english, NOW)).toBe("<1 min");
    expect(formatUnsentAge(ago(5 * 60_000), english, NOW)).toBe("5 min");
    expect(formatUnsentAge(ago(125 * 60_000), english, NOW)).toBe("2 h 5 min");
    expect(formatUnsentAge(ago(26 * 3_600_000), english, NOW)).toBe("1 d 2 h");
  });

  it("formats in Albanian", () => {
    expect(formatUnsentAge(ago(125 * 60_000), albanian, NOW)).toBe("2 orë 5 min");
    expect(formatUnsentAge(ago(26 * 3_600_000), albanian, NOW)).toBe("1 ditë 2 orë");
  });
});
