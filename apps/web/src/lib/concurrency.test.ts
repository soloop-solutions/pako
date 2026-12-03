import { ApiException } from "@pako/shared";
import { describe, expect, it } from "vitest";

import { getApiErrorMessage } from "@/api/client";
import { isConcurrencyConflict } from "@/lib/concurrency";

const conflict = (body: string) => new ApiException("conflict", 409, body, {}, null);

describe("isConcurrencyConflict", () => {
  it("recognises the ProblemDetails a stale save returns", () => {
    expect(isConcurrencyConflict(conflict(JSON.stringify({ status: 409, title: "Modified by another user" })))).toBe(true);
  });

  it("matches on the stable code and rejects other codes", () => {
    expect(isConcurrencyConflict(conflict(JSON.stringify({ code: "ConcurrencyConflict", title: "x" })))).toBe(true);
    expect(isConcurrencyConflict(conflict(JSON.stringify({ code: "DuplicateValue", title: "Already used" })))).toBe(false);
    expect(isConcurrencyConflict(conflict(JSON.stringify({ code: "RecordInUse", title: "In use" })))).toBe(false);
  });

  it("does not mistake a business conflict for a stale save", () => {
    expect(isConcurrencyConflict(conflict(JSON.stringify("This partner cannot be deleted. Archive it instead.")))).toBe(false);
    expect(isConcurrencyConflict(conflict(JSON.stringify({ error: "Tax number already used" })))).toBe(false);
  });

  it("ignores other statuses and other errors", () => {
    expect(isConcurrencyConflict(new ApiException("bad", 400, "{}", {}, null))).toBe(false);
    expect(isConcurrencyConflict(new Error("x"))).toBe(false);
  });

  it("shows the server's own message for a non-concurrency 409", () => {
    expect(getApiErrorMessage(conflict(JSON.stringify({ code: "DuplicateValue", title: "Tax number already used" })))).toBe("Tax number already used");
    expect(getApiErrorMessage(conflict(JSON.stringify({ code: "ConcurrencyConflict", title: "x" })))).toContain("modified by another user");
  });
});
