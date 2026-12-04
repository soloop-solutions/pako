# MANUALI I PERDORUESIT DHE UDHEZIMET BAZE PER PERDORIM

**Softueri:** PAKO — Softuer Elektronik Fiskal (SEF)
**Versioni:** 1.0
**Zhvilluesi:** Soloop Solutions Sh.p.k.

---

## 1. Hyrje

PAKO eshte nje softuer i kontabilitetit dhe ERP-it per ndermarrje te vogla dhe te mesme ne
Kosove, me modul te integruar per piken e shitjes (POS) dhe fiskalizimin elektronik (SEF).

Ky manual pershkruan hapat baze per instalimin, konfigurimin dhe perdorimin e modulit SEF.

## 2. Instalimi

### 2.1. Kerkesat minimale
- Kompjuter me shfletues te internetit (Chrome, Firefox, Edge)
- Lidhje interneti per transmetimin e te dhenave ne ATK
- Printer termik (58-100mm) per printimin e kuponeve fiskale

### 2.2. Hapat e instalimit
1. Hapni shfletuesin dhe shkruani adresen e PAKO-s (te dhene nga administratori)
2. Kycuni me emrin e perdoruesit dhe fjalekalimin
3. Zgjidhni kompaninë nga lista (nese keni qasje ne me shume se nje)

## 3. Konfigurimi i pikave te shitjes

### 3.1. Krijimi i dyqanit (Store)
1. Shkoni te **POS > Cilesimet > Dyqanet**
2. Klikoni **Shto dyqan**
3. Plotesoni: Kodi, Emri, Adresa, Vendndodhja, Numri i njesise fiskale (BranchId)
4. Zgjidhni magazinen dhe listen e cmimeve
5. Ruani

### 3.2. Krijimi i arkes (Register)
1. Shkoni te **POS > Cilesimet > Arkat**
2. Klikoni **Shto arke**
3. Plotesoni: Kodi, Emri, Numri i POS-it fiskal (PosId), Llogaria e arkes
4. Menyra fiskale: **Trajnim** (per testim) ose **SEF** (per perdorim real)
5. Ruani

### 3.3. Regjistrimi ne ATK (Onboarding)
1. Sigurohuni qe kompania ka NUI te vendosur ne cilesimet e kompanise
2. Sigurohuni qe ATK_APPLICATION_ID eshte konfiguruar
3. Shkoni te arka qe doni te regjistroni
4. Klikoni **Lidhu me ATK**
5. Sistemi verifikon biznesin me ATK dhe merr kodin e verifikimit
6. Klikoni **Gjenero certifikaten** — sistemi gjeneron celsin, dergon CSR, dhe merr certifikaten
7. Certifikata ruhet automatikisht. Arka eshte gati per SEF

### 3.4. Kalimi nga Trajnim ne SEF
1. Pas regjistrimit ne ATK, ndryshoni menyren fiskale te arkes ne **SEF**
2. Nga ky moment, cdo shitje gjeneron nje kupon fiskal te vertete

## 4. Perdorimi i arkes (shitja)

### 4.1. Hapja e sesionit
1. Shkoni te **POS** dhe zgjidhni arken
2. Klikoni **Hap sesionin**
3. Vendosni shumen fillestare te arkes (opening float)

### 4.2. Regjistrimi i nje shitjeje
1. Skanoni barkodin ose kerkoni artikullin
2. Artikujt shtohen ne shporte
3. Klikoni **Pagesa**
4. Zgjidhni menyren e pageses (kesh, kartele, etj.)
5. Konfirmoni pagesen
6. Kuponi fiskal printohet automatikisht me kod QR

### 4.3. Kuponi fiskal
Kuponi i printuar permban:
- Emrin e tatimpaguesit, NUI, Numrin e TVSH-se
- Emrin e njesise dhe adresen
- Numrin e operatorit
- Artikujt me sasi, cmim (4 decimale), shume, norme TVSH
- Totalin per pagese, totalin pa TVSH
- Menyren e pageses
- TVSH per cdo norme
- Numrin unik te kuponit (CouponId), numrin ditor
- Kodin QR per verifikim
- Logon fiskale RKS MF
- Tekstin "e-kupon"

### 4.4. Kthimi i artikujve
1. Gjeni porosine origjinale
2. Zgjidhni artikujt per kthim dhe sasine
3. Shkruani arsyen
4. Konfirmoni — gjenerohet kuponi i kthimit me referencen e kuponit origjinal

### 4.5. Anulimi i kuponit
1. Gjeni porosine origjinale
2. Klikoni **Anulo**
3. Shkruani arsyen e anulimit (e detyruar)
4. Konfirmoni — gjenerohet kuponi i anulimit me arsyen dhe referencen

### 4.6. Mbyllja e sesionit (Z-Report)
1. Klikoni **Mbyll sesionin**
2. Numroni parat ne arke
3. Sistemi tregon raportin e dites: shitjet, kthimet, anulimet, TVSH per norme, menyre pagese
4. Konfirmoni mbylljen

## 5. Modaliteti offline

- Nese humb lidhja me internetin gjate nje shitjeje, sistemi njofton operatorin
- Per arkat ne menyre SEF: shitja bllokohet derisa te kthehet lidhja (serveri duhet per nenshkrim)
- Per arkat ne menyre Trajnim: shitja ruhet lokalisht dhe sinkronizohet automatikisht
- Kuponet qe nuk arriten te transmetohen ne ATK ritranmetohen automatikisht brenda 48 oreve

## 6. Raportet fiskale

### 6.1. Raporti i sesionit (X-Report)
- Totalet aktuale gjate dites pa e mbyllur sesionin

### 6.2. Raporti fiskal per periudhe
- Shkoni te **POS > Raportet > Raporti Fiskal**
- Zgjidhni periudhen, dyqanin dhe arken
- Raporti tregon: numrin e kuponeve, totalet, TVSH per norme, pagesa per metode, statusi ATK
- Eksportoni ne Excel ose CSV per inspektorin e ATK-se

### 6.3. Regjistri i transmetimit
- Cdo tentative per transmetim te kuponit ne ATK regjistrohet
- Data, ora, numri i kuponit, rezultati, koha e pergjigjjes
- Eksportoni ne CSV ose Excel

## 7. Siguria

- Fjalekalimi i perdoruesit nuk duhet te ndahet me askend
- Celesi privat i arkes mbrohet me enkriptim ne baze te dhenash
- Kycuni me PIN ne arkat e perbashketa (restorant, etj.)
- Gjurma e auditimit regjistron cdo veprim

## 8. Ndihma dhe mbeshteja

Per ndihme teknike kontaktoni Soloop Solutions:
- E-mail: [te plotesohet]
- Telefoni: [te plotesohet]

---

*Ky manual eshte pergatitur nga Soloop Solutions Sh.p.k. per perdoruesit e Softuerit
Elektronik Fiskal PAKO.*
