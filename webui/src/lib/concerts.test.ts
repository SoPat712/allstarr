import { describe, expect, it } from "vitest";
import { concertWhen, concertWhere, parsePlace, placeLabel, saleState, statusMessage } from "./concerts";

describe("concerts", () => {
  it("names the place the way a listener reads it", () => {
    expect(placeLabel(null)).toBeNull();
    expect(placeLabel({ countryCode: "US", city: "Brooklyn", latitude: null, longitude: null, radiusKm: 100 })).toBe("Brooklyn, US within 100 km");
    expect(placeLabel({ countryCode: "GB", city: null, latitude: null, longitude: null, radiusKm: 100 })).toBe("anywhere in GB");
  });

  it("gives the venue's own date and time, and says when either is not announced", () => {
    expect(concertWhen({ date: "2027-03-14", time: "20:00" }, "en-GB")).toBe("Sun, 14 Mar 2027 · 20:00");
    expect(concertWhen({ date: "2027-03-14", time: null }, "en-GB")).toBe("Sun, 14 Mar 2027");
    expect(concertWhen({ date: null, time: null })).toBe("Date to be announced");
    expect(concertWhere({ venue: { name: "Kings Theatre", city: "Brooklyn", region: "NY", countryCode: "US" }, distanceKm: 4.2 })).toBe("Kings Theatre, Brooklyn, US · 4 km away");
  });

  it("labels the sale states it knows and leaves the rest unlabelled", () => {
    expect(saleState("onSale")).toEqual({ label: "On sale", tone: "ok" });
    expect(saleState("cancelled")?.tone).toBe("stop");
    expect(saleState("unknown")).toBeNull();
  });

  it("tells an administrator where to fix concerts and a listener whom to ask", () => {
    expect(statusMessage({ status: "ready", resumesAt: null }, false)).toBeNull();
    expect(statusMessage({ status: "notSetUp", resumesAt: null }, true)).toContain("Settings › Advanced › Concerts");
    expect(statusMessage({ status: "notSetUp", resumesAt: null }, false)).toContain("Ask your administrator");
    expect(statusMessage({ status: "keyRejected", resumesAt: null }, true)).toContain("refused the saved key");
  });

  it("checks a place before it is saved", () => {
    expect(parsePlace("gb", " Leeds ", "50")).toEqual({ place: { countryCode: "GB", city: "Leeds", radiusKm: 50 }, error: null });
    expect(parsePlace("United Kingdom", "", "").error).toContain("two-letter country code");
    expect(parsePlace("US", "", "900").error).toContain("between 1 and 500");
    expect(parsePlace("US", "", "").place?.radiusKm).toBe(100);
    // A number field bound with bind:value hands over a number, or null when it is cleared.
    expect(parsePlace("US", "", 50).place?.radiusKm).toBe(50);
    expect(parsePlace("US", "", null).place?.radiusKm).toBe(100);
  });
});
