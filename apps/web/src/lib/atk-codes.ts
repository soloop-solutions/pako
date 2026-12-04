/** ATK official measurement unit codes (AI MF 01/2026, Annex 5). */
export const ATK_UNITS = [
  { code: "EA", name: "Një (njësi)", description: "Pjese individuale" },
  { code: "CP", name: "Copë", description: "Pjese identike" },
  { code: "LTR", name: "Litër", description: "Matje e lendes ne gjendje te lenget" },
  { code: "SEC", name: "Sekondë", description: "Njesi matese e kohes" },
  { code: "MIN", name: "Minutë", description: "Njesi matese e kohes" },
  { code: "HUR", name: "Orë", description: "Njesi matese e kohes" },
  { code: "DAY", name: "Ditë", description: "Njesi matese e kohes" },
  { code: "MON", name: "Muaj", description: "Njesi matese e kohes" },
  { code: "ANN", name: "Vite", description: "Njesi matese e kohes" },
  { code: "KGB", name: "Kilogram bruto", description: "Njesi matese e peshes me paketim" },
  { code: "KGN", name: "Kilogram neto", description: "Njesi matese e peshes vetem permbajtja" },
  { code: "TN", name: "Ton", description: "Njesi matese e peshes" },
  { code: "GRM", name: "Gram", description: "Njesi matese e peshes" },
  { code: "M4", name: "Vlerë monetare", description: "" },
  { code: "UDH", name: "Udhetim", description: "Udhetim nga nje vend ne vendin tjeter" },
  { code: "KMT", name: "km", description: "Njesi matese e largesise" },
  { code: "LM", name: "Metër linear", description: "Njesi matese e gjatesise" },
  { code: "MTS", name: "m2", description: "Njesi matese e siperfaqes" },
  { code: "MTV", name: "m3", description: "Njesi matese e vellimit" },
  { code: "MSK", name: "m/s2", description: "Njesi matese e largesise" },
  { code: "KËH", name: "Këh", description: "Njesi matese e Fuqise" },
  { code: "NFJ", name: "Numri i fjalëve", description: "Njesi matese e tekstit" },
  { code: "NFQ", name: "Numri i faqeve", description: "Njesi matese e largesise" },
  { code: "PRQ", name: "Përqindje për njëqind", description: "" },
  { code: "DP", name: "Ditë pune", description: "Njesi matese e kohes" },
  { code: "OP", name: "Orë pune", description: "Njesi matese e kohes" },
  { code: "PRD", name: "Përdorim", description: "Njesi matese per numrin e perdorimeve" },
  { code: "PAL", name: "Palë", description: "Njesi matese" },
  { code: "XBX", name: "Kuti", description: "Njesi matese" },
  { code: "PK", name: "Pako", description: "Njesi matese" },
  { code: "SET", name: "Set", description: "Njesi matese" },
] as const;

/** ATK official article category codes (AI MF 01/2026, Annex 5). */
export const ATK_CATEGORIES = [
  { code: "TT", name: "Të Tjera", description: "Generic/Other" },
  { code: "UR", name: "Ushqim Restorani", description: "Ushqim Restorani te krijuar ne kuzhinen e tyre" },
  { code: "AU", name: "Artikuj Ushqimore", description: "Artikuj Ushqimore nga dyqanet me pakice" },
  { code: "VM", name: "Vashmbathje", description: "Artikuj Vashmbathje, Tesha, Kepuce" },
  { code: "KO", name: "Kozmetike", description: "Kozmetike, Materiale per zbukurim" },
  { code: "AP", name: "Auto Pjese", description: "Auto Pjese, nga auto sevriset dhe dyqanet" },
  { code: "BM", name: "Barna Mjeksore", description: "Barna mjeksore, Ilaqe" },
  { code: "PM", name: "Paisje Medicionale", description: "Aparatura te ndryshme medicionale" },
  { code: "PP", name: "Peme dhe Perime", description: "Peme dhe Perime" },
  { code: "PE", name: "Paisje Elektronike", description: "Paisje elektronie, Audio Video Paisje" },
  { code: "PS", name: "Paisje Shtepiake", description: "Frigorifera, Friza, Shporeta, etj" },
  { code: "PB", name: "Paisje Bujqesore", description: "Makineri Bujqesore" },
  { code: "BB", name: "Barna Bujqesore", description: "Barna Bujqesore" },
  { code: "KB", name: "Karburante", description: "Te gjitha llojet e Naftes dhe te Benzines" },
  { code: "EE", name: "Energji Elektrike", description: "Energji Elektrike" },
  { code: "PSE", name: "Paisje Speciale Elektrike", description: "Paisje Speciale Elektrike" },
  { code: "SM", name: "Sherbime Medicionale", description: "Sherbime Medicionale" },
  { code: "SJ", name: "Sherbime Juridike", description: "Sherbime Juridike" },
  { code: "ST", name: "Sherbime Tjera", description: "Sherbime Tjera" },
  { code: "SK", name: "Sherbime Kontabiliteti", description: "Sherbime Kontabiliteti" },
  { code: "SMK", name: "Sherbime Mekanike", description: "Sherbime Mekanike" },
  { code: "STR", name: "Sherbime Transporti", description: "Sherbime Transporti" },
  { code: "PI", name: "Paisje Industriale", description: "Paisje Industriale, Makineri" },
  { code: "PT", name: "Paisje Transporti", description: "Autobus, Kamiona, Vetura" },
  { code: "SEA", name: "Shërbimet edukative arsimore", description: "Shërbimet edukative arsimore" },
  { code: "KS", name: "Klubet sportive", description: "Klubet sportive" },
  { code: "MN", name: "Material ndërtimor", description: "Tregtia me pakicë e materialit ndërtimor" },
  { code: "SHN", name: "Shërbimet ndërtimore", description: "Shërbimet ndërtimore" },
  { code: "SDG", name: "Shtypi dhe dizajni grafik", description: "Shtypi dhe dizajni grafik" },
  { code: "HT", name: "Hoteleria dhe Turizmi", description: "Hoteleria dhe Turizmi" },
  { code: "SHB", name: "Shërbimet Bankare", description: "Shërbimet Bankare" },
  { code: "STI", name: "Shërbimet e TI", description: "Shërbimet e TI" },
  { code: "SHT", name: "Shërbime të Telekomunikimit", description: "Shërbime të Telekomunikimit" },
  { code: "PBS", name: "Prodhimi Bimor dhe Shtazor", description: "Lule, bimë, farëra, kafshë përkdhelëse" },
  { code: "MPM", name: "Mishi dhe produkt i mishit", description: "Mishi dhe produktet e mishit" },
  { code: "PM", name: "Mielli dhe produktet e miellit", description: "Buka, byreku, etj" },
  { code: "PPD", name: "Prodhimi i produkteve të Drurit", description: "Prodhimi i produkteve të Drurit" },
  { code: "PPH", name: "Prodhimi i produkteve të Hekurit", description: "Prodhimi i produkteve të Hekurit" },
  { code: "PPP", name: "Prodhimi i produkteve të Plastikës", description: "Prodhimi i produkteve të Plastikës" },
  { code: "PPA", name: "Prodhimi i produkteve të Aluminit", description: "Prodhimi i produkteve të Aluminit" },
  { code: "PHN", name: "Pajisje hidraulike dhe të ngrohjes", description: "Pajisje hidraulike dhe të ngrohjes" },
  { code: "SHH", name: "Shërbimet hidraulike", description: "Shërbimet hidraulike" },
  { code: "SUA", name: "Sherbime udhetimi, akomodimi", description: "Agjencionet e udhëtimeve" },
  { code: "SHZ", name: "Sherbime te zbukurimit", description: "Sallonet e floktarisë" },
  { code: "PJA", name: "Pijet jo alkoolike", description: "Pijet jo alkoolike" },
  { code: "PAL", name: "Pijet alkoolike", description: "Pijet alkoolike" },
  { code: "DUH", name: "Duhani", description: "Duhani" },
  { code: "SHM", name: "Sherbime Marketingu", description: "Agjencitë për publicitet" },
  { code: "PRO", name: "Prodhimtaria", description: "Prodhimtaria" },
  { code: "SFV", name: "Shpërndarja e filmave, videove", description: "Filma, video dhe programe televizive" },
  { code: "BSH", name: "Blegtoria dhe Shpezëtaria", description: "Blegtoria dhe Shpezëtaria" },
  { code: "RPK", name: "Riparimi i pajisjeve të komunikimit", description: "Riparimi i pajisjeve të komunikimit" },
  { code: "PTI", name: "Paisje Teknologjis Informative", description: "PC, Llaptop" },
] as const;

const ATK_UNIT_SET: Set<string> = new Set(ATK_UNITS.map((u) => u.code));
const ATK_CATEGORY_SET: Set<string> = new Set(ATK_CATEGORIES.map((c) => c.code));

/** True if the value is one of ATK's 31 official unit codes. */
export function isAtkUnit(value: string): boolean {
  return ATK_UNIT_SET.has(value);
}

/** True if the value is one of ATK's 53 official category codes. */
export function isAtkCategory(value: string): boolean {
  return ATK_CATEGORY_SET.has(value);
}

const UNIT_ALIASES: Record<string, string> = {
  cope: "CP", "copë": "CP", pcs: "EA", piece: "EA", pieces: "EA",
  kg: "KGN", kilogram: "KGN", gram: "GRM", g: "GRM",
  liter: "LTR", litre: "LTR", "litër": "LTR", l: "LTR",
  m: "LM", m2: "MTS", m3: "MTV", km: "KMT",
  hour: "HUR", "orë": "HUR", ore: "HUR", day: "DAY", "ditë": "DAY", dite: "DAY",
  month: "MON", muaj: "MON", year: "ANN", vit: "ANN", vite: "ANN",
  ton: "TN", kwh: "KËH", kWh: "KËH", KWH: "KËH", set: "SET", kuti: "XBX", box: "XBX", pako: "PK", pack: "PK",
  "palë": "PAL", pallet: "PAL",
};

/**
 * Map a custom unit string to the nearest ATK unit code.
 * Returns the ATK code if recognized, otherwise "EA" as the generic fallback.
 */
export function mapToAtkUnit(value: string): string {
  if (isAtkUnit(value)) return value;
  const lower = value.toLowerCase().trim();
  return UNIT_ALIASES[lower] ?? "EA";
}

/**
 * Map a custom category string to the nearest ATK category code.
 * Returns the ATK code if recognized, otherwise "TT" as the generic fallback.
 */
export function mapToAtkCategory(value: string): string {
  if (isAtkCategory(value)) return value;
  return "TT";
}

/** The special value used in the combo selector to indicate "other (custom)" mode. */
export const ATK_CUSTOM_VALUE = "__custom__";
