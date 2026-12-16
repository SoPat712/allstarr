import { json } from "./api-client";

export type ConcertPlace = { countryCode: string; city: string | null; latitude: number | null; longitude: number | null; radiusKm: number };
export type ConcertStatus = "ready" | "notSetUp" | "paused" | "keyRejected" | "unavailable";
export type ConcertSaleStatus = "onSale" | "offSale" | "notYetOnSale" | "cancelled" | "postponed" | "rescheduled" | "unknown";

export type Concert = {
  id: string;
  name: string;
  url: string;
  /** yyyy-MM-dd at the venue; null while to be announced. */
  date: string | null;
  /** HH:mm at the venue; null while to be announced. */
  time: string | null;
  startsAt: string | null;
  timeZone: string | null;
  status: ConcertSaleStatus | string;
  onSaleAt: string | null;
  venue: { name: string | null; city: string | null; region: string | null; countryCode: string | null };
  distanceKm: number | null;
};

export type ConcertArtist = {
  artist: { id: string; name: string; imageUrl: string | null; libraryId?: string | null; aliases?: string[] | null };
  url: string | null;
  nearby: Concert[];
  otherCount: number;
  checkedAt: string | null;
};

export type ConcertList = {
  status: ConcertStatus;
  resumesAt: string | null;
  source: string;
  place: ConcertPlace | null;
  placeIsPersonal: boolean;
  artists: ConcertArtist[];
  followed: number;
  pending: number;
  notFound: number;
};

export type ConcertPlaces = { household: ConcertPlace | null; personal: ConcertPlace | null };
export type ConcertSettings = { keyConfigured: boolean; place: ConcertPlace | null; revision: string; status: ConcertStatus; resumesAt: string | null };
export type ConcertPlaceInput = { countryCode: string; city?: string | null; latitude?: number | null; longitude?: number | null; radiusKm?: number | null };

const base = "/api/admin/concerts";
const send = (method: string, body?: unknown) => ({ method, headers: { "Content-Type": "application/json" }, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });

export const concerts = {
  list: (lookups = 10) => json<ConcertList>(`${base}?lookups=${lookups}`),
  places: () => json<ConcertPlaces>(`${base}/place`),
  setPlace: (place: ConcertPlaceInput) => json<ConcertPlaces>(`${base}/place`, send("PUT", place)),
  clearPlace: () => json<ConcertPlaces>(`${base}/place`, send("DELETE")),
  settings: () => json<ConcertSettings>(`${base}/settings`),
  saveSettings: (body: ConcertPlaceInput & { apiKey?: string | null; revision: string }) => json<ConcertSettings>(`${base}/settings`, send("PUT", body)),
};

/** "Brooklyn, US within 100 km", "anywhere in GB", or null when no place is set. */
export function placeLabel(place: ConcertPlace | null) {
  if (!place) return null;
  if (place.city) return `${place.city}, ${place.countryCode} within ${place.radiusKm} km`;
  if (place.latitude != null && place.longitude != null) return `within ${place.radiusKm} km of ${place.latitude.toFixed(2)}, ${place.longitude.toFixed(2)}`;
  return `anywhere in ${place.countryCode}`;
}

/** The date as the venue gives it: "Sat 14 Mar 2027 · 20:00", or "Date to be announced". */
export function concertWhen(concert: Pick<Concert, "date" | "time">, locale?: string) {
  if (!concert.date) return "Date to be announced";
  const [year, month, day] = concert.date.split("-").map(Number);
  const date = new Date(Date.UTC(year, month - 1, day));
  const text = date.toLocaleDateString(locale, { weekday: "short", day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
  return concert.time ? `${text} · ${concert.time}` : text;
}

export function concertWhere(concert: Pick<Concert, "venue" | "distanceKm">) {
  const place = [concert.venue.name, concert.venue.city, concert.venue.countryCode].filter(Boolean).join(", ");
  return concert.distanceKm != null ? `${place} · ${Math.round(concert.distanceKm)} km away` : place;
}

const saleLabels: Record<string, { label: string; tone: "ok" | "warn" | "stop" | "neutral" | "info" } | undefined> = {
  onSale: { label: "On sale", tone: "ok" },
  notYetOnSale: { label: "Not on sale yet", tone: "info" },
  offSale: { label: "Off sale", tone: "neutral" },
  cancelled: { label: "Cancelled", tone: "stop" },
  postponed: { label: "Postponed", tone: "warn" },
  rescheduled: { label: "Rescheduled", tone: "warn" },
};
export const saleState = (status: string) => saleLabels[status] ?? null;

/** What to tell the listener when concerts can't be shown; null when they can. */
export function statusMessage(list: Pick<ConcertList, "status" | "resumesAt">, administrator: boolean) {
  switch (list.status) {
    case "ready": return null;
    case "notSetUp": return administrator
      ? "Concerts need a free Ticketmaster key. Add it in Settings › Advanced › Concerts."
      : "Concerts aren't set up on this server yet. Ask your administrator to add a Ticketmaster key.";
    case "keyRejected": return administrator
      ? "Ticketmaster refused the saved key. Check it in Settings › Advanced › Concerts."
      : "Concerts are unavailable right now. Your administrator has been told.";
    case "paused": return "Ticketmaster asked Allstarr to wait. Concerts come back on their own" + (list.resumesAt ? ` after ${new Date(list.resumesAt).toLocaleString()}.` : ".");
    default: return "Ticketmaster couldn't be reached. Try again later.";
  }
}

/** Reads a country code, city and radius from a form; a two-letter country is required. */
// A number field bound with bind:value gives a number (or null when empty), so the radius may be either.
export function parsePlace(countryCode: string, city: string, radius: string | number | null): { place: ConcertPlaceInput | null; error: string | null } {
  const country = countryCode.trim().toUpperCase();
  if (!/^[A-Z]{2}$/.test(country)) return { place: null, error: "Enter a two-letter country code, such as US or GB." };
  const text = radius == null ? "" : String(radius).trim();
  const radiusKm = text ? Number(text) : 100;
  if (!Number.isInteger(radiusKm) || radiusKm < 1 || radiusKm > 500) return { place: null, error: "Choose a distance between 1 and 500 km." };
  return { place: { countryCode: country, city: city.trim() || null, radiusKm }, error: null };
}
