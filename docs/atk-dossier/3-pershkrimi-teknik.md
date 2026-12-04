# PERSHKRIMI I PERGJITHSHEM I ZGJIDHJES SOFTUERIKE

**Emri i SEF:** PAKO
**Versioni:** 1.0
**Zhvilluesi:** Soloop Solutions Sh.p.k.
**NUI i zhvilluesit:** 812290427

---

## 1. Pershkrimi i softuerit

PAKO eshte nje Softuer Elektronik Fiskal (SEF) i zhvilluar per regjistrimin dhe raportimin
automatik te transaksioneve financiare te tatimpaguesve ne Republiken e Kosoves, ne perputhje
me Udhezimin Administrativ (MF) Nr. 01/2026 per Shfrytezimin e Pajisjeve Elektronike Fiskale,
Sistemeve Fiskale dhe Softuereve Elektronike Fiskale.

PAKO mundeson:
- Regjistrimin e cdo transaksioni te shitjes ne menyre unike dhe te pandryshueshme
- Gjenerimin e kuponeve fiskale me kod QR per cdo transaksion
- Nenshkrimin digjital te kuponeve me celsin privat ECDSA P-256
- Transmetimin e te dhenave ne kohe reale ne Sistemin Informativ te ATK-se
- Ruajtjen dhe transmetimin automatik te transaksioneve pas rivendosjes se komunikimit
- Raportimin fiskal per kontroll dhe verifikim

## 2. Funksionalitetet kryesore

### 2.1. Regjistrimi i transaksioneve
- Cdo shitje ka nje ID unike te transaksionit (CouponId), date/ore, operator, artikuj, sasi, cmimi
- Transaksionet ruhen ne menyre te pandryshueshme (write-once, read-many)
- Mbeshteten tre lloje kuponesh: Shitje (Sale), Kthim (Return), Anulim (Cancel)
- Kuponet e anulimit dhe kthimit referencohen me kuponin origjinal

### 2.2. Gjenerimi i kuponit fiskal
- Kuponi fiskal permban te gjitha elementet sipas Nenit 7 te UA MF 01/2026
- Kodi QR gjenerohet per cdo kupon, edhe ne modalitetin offline
- Formati: Base64(CitizenCoupon protobuf) | Base64(nenshkrimi ECDSA)

### 2.3. Nenshkrimi digjital
- Algoritmi: ECDSA me kurben P-256 (nistP256)
- Hash: SHA-256
- Procesi: Protobuf serialize -> Base64 -> UTF-8 bytes -> SHA-256 -> ECDSA sign -> Base64
- Nje certifikate per cdo pike shitjeje, e leshuar nga ATK CA

### 2.4. Normat tatimore
- Shkronja A: E perjashtuar nga TVSH (0%)
- Shkronja C: TVSH 0%
- Shkronja D: TVSH 8% (norma e reduktuar)
- Shkronja E: TVSH 18% (norma standarde)
- TVSH llogaritet: neto = bruto / (1 + norma), rrumbullakosur larg zeros

### 2.5. Menyrat e pageses
- Para te gatshme (Cash)
- Kartele krediti (CreditCard)
- Vaucer (Voucher)
- Cek (Cheque)
- Kriptomonedhe (CryptoCurrency)
- Tjera (Other)

### 2.6. Modaliteti offline
- SEF vazhdon te punoje edhe ne mungese te lidhjes me internetin
- Kuponet nenshkruhen lokalisht dhe ruhen ne menyre te sigurt
- Transmetohen automatikisht brenda 48 oreve pas rivendosjes se lidhjes
- Kuponet offline mbartin shkrimin "OFFLINE"
- Kronologjia e numrit te kuponeve respektohet

### 2.7. Gjurma e auditimit
- Cdo ndryshim ne konfigurimin e pikave te shitjes regjistrohet
- Ngjarjet e shitjes, kthimit, anulimit dhe hyrjes regjistrohen
- Zinxhiri i hash-eve SHA-256 garanton integritetin
- Trigger ne baze te dhenash parandalon ndryshimin ose fshirjen

### 2.8. Raportet
- Raporti i sesionit (X-Report): totalet aktuale gjate dites
- Raporti i mbylljes (Z-Report): permbledhja perfundimtare e dites
- Raporti fiskal per periudhe: numri dhe totalet per lloj kuponi, per norme TVSH, per metode pagese
- Eksportime ne CSV dhe XLSX

## 3. Menyra e integrimit me Sistemin e ATK-se

### 3.1. Regjistrimi (Onboarding)
1. POST /ca/verify/{nui} — verifikimi i biznesit, marrja e verification_code
2. Gjenerimi i celesit ECDSA P-256 dhe CSR (C=RKS, O={NUI}, OU={PosId}, L={BranchId}, CN={Emri})
3. POST /ca/signcsr — nenshkrimi i CSR nga ATK CA, marrja e certifikates

### 3.2. Dergimi i kuponeve
- POST /pos/coupon — dergimi i kuponit te nenshkruar (details + signature ne Base64)
- Pergjigjja: transaction_id (numri unik i ATK-se)
- Gabimet 4xx: kuponi refuzohet, ritentativa automatike me backoff
- Gabimet 5xx/rrjeti: kuponi mbetet Pending, ritentativa brenda 48 oreve

### 3.3. Formati i te dhenave
- Protocol Buffers (protobuf) per serializimin e te dhenave
- JSON per kerkesa dhe pergjigje HTTP
- HTTPS per sigurine e komunikimit

### 3.4. Endpoint-et e ATK-se
| Endpoint | Metoda | Qellimi |
|---|---|---|
| /ca/verify/{nui} | POST | Verifikimi i biznesit |
| /ca/signcsr | POST | Nenshkrimi i CSR |
| /pos/coupon | POST | Dergimi i kuponit fiskal |

## 4. Lista e teknologjive te perdorura

### 4.1. Backend (serveri)
- Gjuha: C# (.NET 10)
- Framework: ASP.NET Core
- Baza e te dhenave: PostgreSQL 16
- ORM: Entity Framework Core
- Nenshkrimi: System.Security.Cryptography (ECDSA P-256)
- Protobuf: Google.Protobuf 3.28
- PDF: QuestPDF
- Excel: ClosedXML

### 4.2. Frontend (nderfaqja e perdoruesit)
- Gjuha: TypeScript 5.9
- Framework: React 19
- Ndertimi: Vite 7
- Dizajni: Tailwind CSS v4, shadcn/ui
- Gjuhet: Shqip, Anglisht, Serbisht

### 4.3. Infrastruktura
- Sistemi operativ: Linux ose Windows
- Pritja: Cloud ose server lokal (desktop main PC)
- Komunikimi: HTTPS (TLS 1.2+)
- Enkriptimi i celesave: ASP.NET Data Protection

### 4.4. Siguria
- Autentifikimi: JWT (access token 15 min, refresh token 30 dite)
- Autorizimi: Role-Based Access Control (RBAC)
- Celesi privat i enkriptuar ne baze te dhenash (ASP.NET Data Protection)
- Gjurma e auditimit me zinxhir hash SHA-256
- Trigger ne DB per parandalimin e ndryshimeve ne gjurmen e auditimit

---

*Ky dokument eshte pergatitur nga Soloop Solutions Sh.p.k. per qellime te aplikimit per
certifikimin e Softuerit Elektronik Fiskal PAKO prane Administrates Tatimore te Kosoves.*
