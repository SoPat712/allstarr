type LocalDateTimeOptions = { locale?: string; timeZone?: string };

export function formatLocalDateTime(
  value?: string | null,
  fallback = "Time unavailable",
  options: LocalDateTimeOptions = {},
) {
  const date = value ? new Date(value) : null;
  if (!date || !Number.isFinite(date.getTime())) return fallback;
  return new Intl.DateTimeFormat(options.locale, {
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
    ...(options.timeZone ? { timeZone: options.timeZone } : {}),
  }).format(date);
}

/** The day alone, e.g. "January 26, 2027". */
export function formatLocalDate(
  value?: string | null,
  fallback = "Date unavailable",
  options: LocalDateTimeOptions = {},
) {
  const date = value ? new Date(value) : null;
  if (!date || !Number.isFinite(date.getTime())) return fallback;
  return new Intl.DateTimeFormat(options.locale, {
    year: "numeric",
    month: "long",
    day: "numeric",
    ...(options.timeZone ? { timeZone: options.timeZone } : {}),
  }).format(date);
}

/** The time of day alone, e.g. "7:45 PM", for something happening today. */
export function formatLocalTime(
  value?: string | number | Date | null,
  fallback = "Time unavailable",
  options: LocalDateTimeOptions = {},
) {
  const date = value == null || value === "" ? null : new Date(value);
  if (!date || !Number.isFinite(date.getTime())) return fallback;
  return new Intl.DateTimeFormat(options.locale, {
    hour: "numeric",
    minute: "2-digit",
    ...(options.timeZone ? { timeZone: options.timeZone } : {}),
  }).format(date);
}

/** An hour and minute that belong to no particular day, such as a schedule's. */
export function timeOfDay(hour: number, minute: number) {
  return new Date(Date.UTC(2000, 0, 1, hour, minute)).toLocaleTimeString(undefined, {
    hour: "numeric",
    minute: "2-digit",
    timeZone: "UTC",
  });
}
