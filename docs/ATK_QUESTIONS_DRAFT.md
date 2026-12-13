# Questions for ATK and BNT Technologies (DRAFT)

**DRAFT, NOT SENT.** Erion reviews, edits and sends. External communication is Erion's alone. Nothing here states that PAKO is compliant or certified.

Sources: `docs/superpowers/specs/2026-12-07-sef-separation-design.md` (sections 6 and 9) and `docs/ATK_SEF_ARCHITECTURE_OPTIONS.md` (sections 2 and 5).

Sent by: [ERION TO FILL: sender, date, ATK contact used]

---

## Part 1. Administrata Tatimore e Kosoves (ATK)

Suggested channel: info@atk-ks.org (as listed in the decision paper; Erion to confirm the right desk).

### Framing (EN)

Soloop is developing PAKO, an accounting and ERP product, and intends to apply for certification of its fiscal module (SEF) under Administrative Instruction MF 01/2026. We are considering applying for a Cloud entry and, separately, a Desktop Windows entry. [ERION TO CONFIRM] Before we file, we would like ATK's guidance on the points below, so that our design and our application follow your requirements.

### Kornizë (SQ)

Soloop po zhvillon PAKO, një produkt kontabiliteti dhe ERP, dhe synon të aplikojë për certifikimin e modulit të vet fiskal (SEF) sipas Udhëzimit Administrativ MF 01/2026. Po shqyrtojmë mundësinë të aplikojmë për një regjistrim të llojit Cloud dhe, veçmas, për një regjistrim Desktop Windows. [ERION TO CONFIRM] Para se të aplikojmë, na nevojitet udhëzimi i ATK-së për pikat e mëposhtme, që dizajni dhe aplikimi ynë të jenë në përputhje me kërkesat tuaja.

### Questions / Pyetjet

1. **Offline issuance in testing.**
   - EN: Does certification testing exercise offline issuance (QR code on the receipt, the "OFFLINE" mark, later transmission to ATK) for a Cloud entry? If so, how is it tested and what is checked?
   - SQ: A përfshin testimi i certifikimit lëshimin offline (kodi QR në faturë, shenja "OFFLINE", dërgimi i mëvonshëm te ATK) për një regjistrim të llojit Cloud? Nëse po, si testohet dhe çfarë kontrollohet?

2. **Key custody (Neni 34.2).**
   - EN: For a hosted (Cloud) SEF, is one private key per register, held by the developer's server, acceptable under Neni 34.2? Or must the key be held on the taxpayer's own device? Is the use of an HSM or KMS acceptable?
   - SQ: Për një SEF të ofruar si shërbim cloud, a pranohet sipas Nenit 34.2 një çelës privat për çdo regjistër, i ruajtur në serverin e zhvilluesit? Apo çelësi duhet të ruhet në pajisjen e vetë tatimpaguesit? A pranohet përdorimi i HSM ose KMS?

3. **One ApplicationId, two entries.**
   - EN: May one developer hold one ApplicationId across two entries (Cloud and Desktop Windows)? May the same code base be registered under two entries?
   - SQ: A mund të mbajë një zhvillues një ApplicationId të vetëm për dy regjistrime (Cloud dhe Desktop Windows)? A lejohet që i njëjti kod burimor të regjistrohet në dy regjistrime?

4. **Notification under Conditions Art. 7(4).**
   - EN: Does a release of the ERP or host software that does not change how fiscal data is generated, stored or transmitted require notification under Art. 7(4) of the Conditions?
   - SQ: A kërkon njoftim sipas Nenit 7(4) të Kushteve publikimi i një versioni të ERP-së ose të softuerit pritës që nuk ndryshon mënyrën e gjenerimit, ruajtjes apo dërgimit të të dhënave fiskale?

5. **Meaning of "its own thing".**
   - EN: We have been advised that the SEF should be "its own thing". [ERION TO CONFIRM: who said the SEF should be its own thing, ATK or certified developers] What exactly does this require: a separate repository, a separate ApplicationId, a separate deployment, or only a separate certification?
   - SQ: Na është sugjeruar që SEF-i duhet të jetë "një gjë më vete". Çfarë kërkohet saktësisht me këtë: repozitor i veçantë, ApplicationId i veçantë, instalim (deployment) i veçantë, apo vetëm certifikim i veçantë?

6. **Querying received coupons.**
   - EN: Does ATK expose any API through which a developer can query the coupons ATK holds for a given register?
   - SQ: A ofron ATK ndonjë API përmes së cilës zhvilluesi mund të kërkojë kuponët që ATK i ka të regjistruar për një regjistër të caktuar?

7. **Transmission by a different party.**
   - EN: If the machine that signed a coupon is lost before transmitting it, may a coupon already signed by that register be transmitted by a different party (for example, a cloud-held copy)?
   - SQ: Nëse makina që ka nënshkruar një kupon humbet para se ta dërgojë, a lejohet që kuponi i nënshkruar tashmë nga ai regjistër të dërgohet nga një palë tjetër (p.sh. nga një kopje e ruajtur në cloud)?

8. **Idempotence of repeated transmission.**
   - EN: Please confirm whether a repeated transmission of the same coupon is idempotent (it is accepted or acknowledged without creating a duplicate or an error).
   - SQ: Ju lutemi konfirmoni nëse dërgimi i përsëritur i të njëjtit kupon është idempotent (pranohet ose konfirmohet pa krijuar dublikat apo gabim).

9. **Neni 44.6 submission format.**
   - EN: What is the expected format (file type, fields, channel) for the submission of unfiscalised receipts by the 10th of the following month under Neni 44.6?
   - SQ: Cili është formati i pritur (lloji i skedarit, fushat, kanali) për dorëzimin e faturave të pafiskalizuara deri më 10 të muajit pasues sipas Nenit 44.6?

10. **SEF identification number.**
    - EN: Please confirm the format of the SEF identification number, `[unit]-[NUI]-[POS]`, and whether NUI means the business number or the fiscal number.
    - SQ: Ju lutemi konfirmoni formatin e numrit identifikues të SEF-it, `[unit]-[NUI]-[POS]`, dhe nëse NUI nënkupton numrin e biznesit apo numrin fiskal.

---

## Part 2. BNT Technologies SH.P.K.

BNT Technologies holds the only Cloud entry in ATK's public register: "Bills Cloud / Hibrid", certified 19.10.2026, SEF number 030957818235 (https://apps.atk-ks.org/sefaplikimi/PublicSEF/Details/35).

Contact as published on that ATK page (fetched 2026-12-07; no company address is listed there):
- Website: https://bills-ks.com/
- E-mail: info@bills-ks.com
- Phone: +383 48 885 882 (published as +38348885882)

### Framing (EN)

Soloop is a software developer preparing to certify its own SEF. We saw that your product, Bills Cloud / Hibrid, is the only Cloud entry in ATK's register. We would be grateful for a short exchange about your experience of certification. We do not ask for anything confidential about your product; general answers are enough.

### Kornizë (SQ)

Soloop është zhvillues softueri dhe po përgatitet të certifikojë SEF-in e vet. Kemi vënë re se produkti juaj, Bills Cloud / Hibrid, është i vetmi regjistrim i llojit Cloud në regjistrin e ATK-së. Do t'ju ishim mirënjohës për një shkëmbim të shkurtër mbi përvojën tuaj me certifikimin. Nuk kërkojmë asgjë konfidenciale rreth produktit tuaj; mjaftojnë përgjigje të përgjithshme.

### Questions / Pyetjet

1. **Testing of the Cloud entry.**
   - EN: How was your Cloud entry tested by ATK, and was offline issuance part of the test? What exactly was checked?
   - SQ: Si e ka testuar ATK regjistrimin tuaj Cloud, dhe a ishte lëshimi offline pjesë e testit? Çfarë u kontrollua saktësisht?

2. **Key custody.**
   - EN: Where are the signing keys held (on your servers, on the customer's device, in an HSM or KMS)? Did ATK question this?
   - SQ: Ku ruhen çelësat e nënshkrimit (në serverët tuaj, në pajisjen e klientit, në HSM ose KMS)? A e ka vënë ATK në pyetje këtë zgjidhje?

3. **Local component.**
   - EN: Do you ship any local component (an agent, station or application) installed at the customer's premises, alongside the cloud service?
   - SQ: A shpërndani ndonjë komponentë lokale (agjent, stacion ose aplikacion) të instaluar te klienti, përveç shërbimit cloud?

4. **Duration and rounds.**
   - EN: How long did certification take, from application to certificate, and how many rounds of testing or corrections were needed?
   - SQ: Sa zgjati certifikimi, nga aplikimi deri te certifikata, dhe sa raunde testimi ose korrigjimi u nevojitën?

5. **Re-certification.**
   - EN: After certification, did ATK ask you to re-certify after an update? If so, what triggered it?
   - SQ: Pas certifikimit, a ka kërkuar ATK ri-certifikim pas ndonjë përditësimi? Nëse po, çfarë e shkaktoi?

---

Sent by: [ERION TO FILL: sender, date, ATK contact used]
