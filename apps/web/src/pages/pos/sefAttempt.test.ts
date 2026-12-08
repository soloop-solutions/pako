import { ApiException } from "@pako/shared";
import { describe, expect, it } from "vitest";

import { isSefUnavailable } from "@/pages/pos/sefAttempt";

describe("isSefUnavailable", () => {
  it("treats a refusal PAKO wrote (PosSefRefused, 502) as final, and a gateway 502, 503, 504 or lost answer as unavailable", () => {
    expect(isSefUnavailable(new ApiException("refused", 502, JSON.stringify("The fiscal service refused the request. The sale was not saved."), {}, null))).toBe(false);
    expect(isSefUnavailable(new ApiException("bad gateway", 502, "<html><body>502 Bad Gateway</body></html>", {}, null))).toBe(true);
    expect(isSefUnavailable(new ApiException("unavailable", 503, JSON.stringify("The fiscal service is unavailable."), {}, null))).toBe(true);
    expect(isSefUnavailable(new ApiException("timeout", 504, "", {}, null))).toBe(true);
    expect(isSefUnavailable(new TypeError("Failed to fetch"))).toBe(true);
    expect(isSefUnavailable(new ApiException("bad", 400, JSON.stringify("Bad request"), {}, null))).toBe(false);
  });
});
