using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Companies;
using Pako.Domain.Hr;
using Pako.Domain.Pos;
using Pako.Domain.Shared;
using Sef.Fiscal.Xk;
using Pako.Infrastructure;
using SefClient = Sef.Client.SefClient;
using SefProblemException = Sef.Client.SefProblemException;
using SefUnavailableException = Sef.Client.SefUnavailableException;
using SefProblemCodes = Sef.Contracts.ProblemCodes;
using SefRegisterResponse = Sef.Contracts.RegisterResponse;

namespace Pako.Api.Controllers;

// docs/POS_PLAN.md — the point of sale. Pos: Read sees sessions and orders; Write sells, moves cash
// and closes its own session; Approve sets up stores and registers and makes returns and
// cancellations (D14). Every request is refused while the company's POS module is off.
[ApiController]
[Route("api/companies/{companyId:guid}/pos")]
[Authorize]
public class PosController : ControllerBase
{
    private readonly PakoDbContext _db;
    private readonly PosService _pos;
    private readonly PriceListService _prices;
    private readonly IStringLocalizer<ErrorMessages> _localizer;
    private readonly CompanyAccessContext _access;

    private readonly PosOperatorService _operators;
    private readonly ILogger<PosController> _logger;

    public PosController(PakoDbContext db, PosService pos, PriceListService prices, IStringLocalizer<ErrorMessages> localizer, CompanyAccessContext access,
        PosOperatorService operators, ILogger<PosController>? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PosController>.Instance;
        _db = db;
        _pos = pos;
        _prices = prices;
        _localizer = localizer;
        _access = access;
        _operators = operators;
    }

    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // ---- Stores ----

    [HttpGet("stores", Name = "ListPosStores")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<StoreResponse>>> Stores(Guid companyId) =>
        Ok((await _db.PosStores.AsNoTracking().Where(s => s.CompanyId == companyId).OrderBy(s => s.Code).ToListAsync()).Select(ToResponse).ToList());

    [HttpPost("stores", Name = "CreatePosStore")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    [ProducesResponseType(typeof(StoreResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<StoreResponse>> CreateStore(Guid companyId, SaveStoreRequest request)
    {
        if (await ValidateStoreAsync(companyId, null, request) is { } error) return BadRequest(error);
        var store = new Store { Id = Guid.NewGuid(), CompanyId = companyId };
        Apply(store, request);
        _db.PosStores.Add(store);
        await _db.SaveChangesAsync();
        return StatusCode(StatusCodes.Status201Created, ToResponse(store));
    }

    [HttpPut("stores/{storeId:guid}", Name = "UpdatePosStore")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<StoreResponse>> UpdateStore(Guid companyId, Guid storeId, SaveStoreRequest request)
    {
        var store = await _db.PosStores.FirstOrDefaultAsync(s => s.Id == storeId && s.CompanyId == companyId);
        if (store is null) return NotFound();
        if (await ValidateStoreAsync(companyId, storeId, request) is { } error) return BadRequest(error);
        if (store.FiscalBranchNumber != request.FiscalBranchNumber
            && await _db.PosRegisters.AnyAsync(r => r.StoreId == storeId && r.SefRegisterId != null))
        {
            return Conflict(_localizer["PosSefRegisterFieldsFrozen"].Value);
        }
        // ATK knows the shop by its branch number: once a coupon carries it, it can't change.
        if (store.FiscalBranchNumber != request.FiscalBranchNumber
            && await _db.FiscalDocuments.AnyAsync(d => _db.PosRegisters.Any(r => r.Id == d.RegisterId && r.StoreId == storeId)))
        {
            return BadRequest(_localizer["PosFiscalIdentityLocked"].Value);
        }
        Apply(store, request);
        await _db.SaveChangesAsync();
        return Ok(ToResponse(store));
    }

    private async Task<string?> ValidateStoreAsync(Guid companyId, Guid? id, SaveStoreRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Code) || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Location)) return _localizer["PosStoreFieldsRequired"].Value;
        if (r.FiscalBranchNumber is < 1 or > 999) return _localizer["PosBranchNumberInvalid"].Value;
        if (await _db.PosStores.AnyAsync(s => s.CompanyId == companyId && s.Id != id && (s.Code == r.Code.Trim().ToUpper() || s.FiscalBranchNumber == r.FiscalBranchNumber)))
        {
            return _localizer["PosStoreTaken"].Value;
        }
        if (!await _db.Warehouses.AnyAsync(w => w.Id == r.WarehouseId && w.CompanyId == companyId && w.IsActive)) return _localizer["WarehouseNotFound"].Value;
        if (r.PriceListId is { } p && !await _db.PriceLists.AnyAsync(x => x.Id == p && x.CompanyId == companyId)) return _localizer["PriceListNotFound"].Value;
        if (r.TipsAccountId is { } t && !await _db.Accounts.AnyAsync(a => a.Id == t && a.CompanyId == companyId && a.IsActive && a.IsPostable)) return _localizer["PosAccountInvalid"].Value;
        if (r.TouristTaxItemId is { } tt && !await _db.Items.AnyAsync(i => i.Id == tt && i.CompanyId == companyId)) return _localizer["PosItemNotFound"].Value;
        return null;
    }

    private static void Apply(Store s, SaveStoreRequest r)
    {
        s.Code = r.Code.Trim().ToUpperInvariant();
        s.Name = r.Name.Trim();
        s.Address = string.IsNullOrWhiteSpace(r.Address) ? null : r.Address.Trim();
        s.FiscalBranchNumber = r.FiscalBranchNumber;
        s.Location = r.Location.Trim();
        s.WarehouseId = r.WarehouseId;
        s.PriceListId = r.PriceListId;
        s.ReceiptHeader = string.IsNullOrWhiteSpace(r.ReceiptHeader) ? null : r.ReceiptHeader.Trim();
        s.ReceiptFooter = string.IsNullOrWhiteSpace(r.ReceiptFooter) ? null : r.ReceiptFooter.Trim();
        s.IsActive = r.IsActive;
        s.TipsAccountId = r.TipsAccountId;
        s.TouristTaxItemId = r.TouristTaxItemId;
    }

    private static StoreResponse ToResponse(Store s) => new(s.Id, s.Code, s.Name, s.Address, s.FiscalBranchNumber, s.Location, s.WarehouseId,
        s.PriceListId, s.ReceiptHeader, s.ReceiptFooter, s.IsActive, s.TipsAccountId, s.TouristTaxItemId, s.BookingToken);

    // ---- Registers ----

    [HttpGet("registers", Name = "ListPosRegisters")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<RegisterResponse>>> Registers(Guid companyId)
    {
        var registers = await _db.PosRegisters.AsNoTracking().Where(r => r.CompanyId == companyId).OrderBy(r => r.Code).ToListAsync();
        var result = new List<RegisterResponse>();
        foreach (var r in registers) result.Add(await RegisterResponseAsync(r));
        return Ok(result);
    }

    [HttpPost("registers", Name = "CreatePosRegister")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<RegisterResponse>> CreateRegister(Guid companyId, SaveRegisterRequest request)
    {
        if (await ValidateRegisterAsync(companyId, null, request) is { } error) return BadRequest(error);
        var register = new PosRegister { Id = Guid.NewGuid(), CompanyId = companyId };
        Apply(register, request);
        _db.PosRegisters.Add(register);
        await _db.SaveChangesAsync();
        return StatusCode(StatusCodes.Status201Created, await RegisterResponseAsync(register));
    }

    [HttpPut("registers/{registerId:guid}", Name = "UpdatePosRegister")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<RegisterResponse>> UpdateRegister(Guid companyId, Guid registerId, SaveRegisterRequest request)
    {
        var register = await _db.PosRegisters.FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        if (await ValidateRegisterAsync(companyId, registerId, request) is { } error) return BadRequest(error);
        var fiscalizationNumber = string.IsNullOrWhiteSpace(request.FiscalizationNumber) ? null : request.FiscalizationNumber.Trim();
        if (register.SefRegisterId is not null
            && (register.StoreId != request.StoreId || register.FiscalPosNumber != request.FiscalPosNumber || register.FiscalizationNumber != fiscalizationNumber))
        {
            return Conflict(_localizer["PosSefRegisterFieldsFrozen"].Value);
        }
        if (register.FiscalMode != FiscalMode.Training && request.FiscalMode == FiscalMode.Training
            && await _db.FiscalDocuments.AnyAsync(d => d.RegisterId == registerId && d.Type != FiscalDocumentType.Training))
        {
            return BadRequest(_localizer["PosFiscalModeLocked"].Value);
        }
        // The fiscal identity of a till can't move while a session is open.
        if ((register.StoreId != request.StoreId || register.FiscalPosNumber != request.FiscalPosNumber || register.FiscalMode != request.FiscalMode)
            && await _db.PosSessions.AnyAsync(s => s.RegisterId == registerId && s.State == PosSessionState.Open))
        {
            return BadRequest(_localizer["PosSessionAlreadyOpen"].Value);
        }
        // Nor once a coupon carries it: ATK knows the till by branch and POS number.
        if ((register.StoreId != request.StoreId || register.FiscalPosNumber != request.FiscalPosNumber)
            && await _db.FiscalDocuments.AnyAsync(d => d.RegisterId == registerId))
        {
            return BadRequest(_localizer["PosFiscalIdentityLocked"].Value);
        }
        var modeChange = register.FiscalMode != request.FiscalMode ? $"{register.FiscalMode} -> {request.FiscalMode}" : null;
        Apply(register, request);
        if (modeChange is not null) StageFiscalEvent(register, "FiscalModeChanged", modeChange);
        await _db.SaveChangesAsync();
        return Ok(await RegisterResponseAsync(register));
    }

    // The certificate ATK's CA signed for the till (Art. 34). Only its public part is kept here.
    [HttpPut("registers/{registerId:guid}/certificate", Name = "SavePosRegisterCertificate")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<RegisterResponse>> SaveCertificate(Guid companyId, Guid registerId, SaveRegisterCertificateRequest request,
        [FromServices] AtkOptions atkOptions, [FromServices] IFiscalKeyProtector keyProtector,
        [FromServices] SefModeOptions? sefMode = null, [FromServices] SefClientFactory? sefClients = null, [FromServices] FiscalHostedPolicy? hostedPolicy = null)
    {
        if (hostedPolicy?.SigningDisabled == true) return BadRequest(_localizer["FiscalHostedSigningDisabled"].Value);
        var register = await _db.PosRegisters.FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        if (request.CertificatePem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)) return BadRequest(_localizer["PosPrivateKeyRefused"].Value);
        if (sefMode?.SignsInSef == true)
        {
            var (sefClient, sefError) = await SefClientForAsync(register, sefClients, sefMode.Mode);
            return sefClient is null ? sefError! : await SaveCertificateThroughSefAsync(register, request.CertificatePem, sefClient);
        }
        var holdsKey = !string.IsNullOrEmpty(register.EncryptedPrivateKeyPem);
        if (atkOptions.Strict && atkOptions.CaRoots.Count == 0 && !holdsKey) return BadRequest(_localizer["PosCertificateUploadDisabled"].Value);

        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(request.CertificatePem);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return BadRequest(_localizer["PosCertificateInvalid"].Value);
        }
        using (certificate)
        {
            try
            {
                var (publicKey, notBefore, notAfter, thumbprint) = FiscalPki.ReadCertificate(request.CertificatePem);
                publicKey.Dispose();
                if (notAfter <= DateTime.UtcNow || notBefore > DateTime.UtcNow.AddMinutes(5)) return BadRequest(_localizer["PosCertificateInvalid"].Value);

                var store = await _db.PosStores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == register.StoreId);
                var company = await _db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId);
                if (store is null || company is null) return NotFound();
                if (!SubjectMatches(certificate, PosService.BusinessIdOf(company), (ulong)store.FiscalBranchNumber, (ulong)register.FiscalPosNumber))
                {
                    return BadRequest(_localizer["PosCertificateSubjectMismatch"].Value);
                }

                var keyMatches = false;
                if (holdsKey)
                {
                    try
                    {
                        using var held = ECDsa.Create();
                        held.ImportFromPem(keyProtector.Unprotect(register.EncryptedPrivateKeyPem!, register.Id));
                        using var presented = certificate.GetECDsaPublicKey();
                        if (presented is null || !held.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(presented.ExportSubjectPublicKeyInfo()))
                        {
                            return BadRequest(_localizer["PosCertificateKeyMismatch"].Value);
                        }
                        keyMatches = true;
                    }
                    catch (Exception ex) when (ex is FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
                    {
                        return BadRequest(_localizer["PosFiscalKeyUnavailable"].Value);
                    }
                }

                var trusted = false;
                if (atkOptions.CaRoots.Count > 0)
                {
                    if (!atkOptions.ChainsToCaRoot(certificate)) return BadRequest(_localizer["PosCertificateNotTrusted"].Value);
                    trusted = true;
                }

                var replacing = register.CertificatePem is not null && register.CertificateThumbprint != thumbprint;
                if (replacing && register.CertificateNotAfter > DateTime.UtcNow && !keyMatches && !trusted)
                {
                    return BadRequest(_localizer["PosCertificateReplacementRefused"].Value);
                }
                if (replacing) ArchiveCertificate(register);
                register.CertificatePem = request.CertificatePem.Trim();
                register.CertificateThumbprint = thumbprint;
                register.CertificateNotAfter = notAfter;
                StageFiscalEvent(register, "CertificateSaved", $"thumbprint={thumbprint}; notAfter={notAfter:O}");
            }
            catch (Exception ex) when (ex is FiscalCouponException or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                return BadRequest(_localizer["PosCertificateInvalid"].Value);
            }
        }
        await _db.SaveChangesAsync();
        return Ok(await RegisterResponseAsync(register));
    }

    private static bool SubjectMatches(X509Certificate2 certificate, ulong nui, ulong branch, ulong pos)
    {
        string? Value(string oid) => certificate.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(r => r.GetSingleElementType().Value == oid).Select(r => r.GetSingleElementValue()).FirstOrDefault();
        return ulong.TryParse(Value("2.5.4.10"), out var o) && o == nui && nui != 0
            && ulong.TryParse(Value("2.5.4.11"), out var ou) && ou == pos
            && ulong.TryParse(Value("2.5.4.7"), out var l) && l == branch;
    }

    // ATK onboarding step 1: verify the business and get a verification code.
    [HttpPost("registers/{registerId:guid}/atk-verify", Name = "AtkVerifyRegister")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<Contracts.AtkVerifyResponse>> AtkVerify(Guid companyId, Guid registerId, [FromServices] AtkFiscalClient atk, [FromServices] AtkOptions atkOptions,
        [FromServices] SefModeOptions? sefMode = null, [FromServices] SefClientFactory? sefClients = null, [FromServices] FiscalHostedPolicy? hostedPolicy = null)
    {
        if (hostedPolicy?.SigningDisabled == true) return BadRequest(_localizer["FiscalHostedSigningDisabled"].Value);
        var register = await _db.PosRegisters.FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == register.StoreId);
        if (store is null) return NotFound();
        var company = await _db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId);
        if (company is null) return NotFound();

        var nui = PosService.BusinessIdOf(company);
        if (nui == 0) return BadRequest(_localizer["PosNuiMissing"].Value);
        if (string.IsNullOrWhiteSpace(register.FiscalizationNumber)) return BadRequest(_localizer["PosFiscalizationNumberMissing"].Value);
        if (store.FiscalBranchNumber <= 0) return BadRequest(_localizer["PosBranchNumberInvalid"].Value);

        if (sefMode?.SignsInSef == true)
        {
            var (sefClient, sefError) = await SefClientForAsync(register, sefClients, sefMode.Mode);
            if (sefClient is null) return sefError!;
            try
            {
                var (sefRegisterId, linkError) = await LinkSefRegisterAsync(register, store, nui, sefClient, sefMode.Mode == SefMode.Local);
                if (linkError is not null) return linkError;
                var verified = await sefClient.VerifyRegisterAsync(sefRegisterId, CancellationToken.None);
                return Ok(new Contracts.AtkVerifyResponse(verified.BusinessName, verified.VerificationCode));
            }
            catch (Exception ex) when (ex is SefProblemException or SefUnavailableException)
            {
                return SefOnboardingError(ex, register);
            }
        }

        try
        {
            var result = await atk.VerifyAsync(nui, register.FiscalizationNumber, (ulong)register.FiscalPosNumber, (ulong)store.FiscalBranchNumber, atkOptions.ApplicationId);
            return Ok(new Contracts.AtkVerifyResponse(result.BusinessName, result.VerificationCode));
        }
        catch (AtkRejectedException ex)
        {
            return BadRequest(new { error = ex.Error });
        }
        catch (AtkUnavailableException ex)
        {
            return StatusCode(502, new { error = ex.Message });
        }
    }

    // ATK onboarding step 2: generate a key, create a CSR, get it signed by ATK's CA, store the certificate.
    [HttpPost("registers/{registerId:guid}/atk-onboard", Name = "AtkOnboardRegister")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<AtkOnboardResponse>> AtkOnboard(Guid companyId, Guid registerId, [FromBody] AtkOnboardRequest request,
        [FromServices] AtkFiscalClient atk, [FromServices] AtkOptions atkOptions, [FromServices] IFiscalKeyProtector keyProtector,
        [FromServices] SefModeOptions? sefMode = null, [FromServices] SefClientFactory? sefClients = null, [FromServices] FiscalHostedPolicy? hostedPolicy = null)
    {
        if (hostedPolicy?.SigningDisabled == true) return BadRequest(_localizer["FiscalHostedSigningDisabled"].Value);
        var register = await _db.PosRegisters.FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == register.StoreId);
        if (store is null) return NotFound();
        var company = await _db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId);
        if (company is null) return NotFound();

        var nui = PosService.BusinessIdOf(company);
        if (nui == 0) return BadRequest(_localizer["PosNuiMissing"].Value);

        var applicationId = atkOptions.ApplicationId;

        if (register.CertificatePem is not null
            && await _db.FiscalDocuments.AnyAsync(d => d.RegisterId == registerId && (d.AtkStatus == AtkStatus.Pending || d.AtkStatus == AtkStatus.SefManaged)))
        {
            return BadRequest(_localizer["PosReonboardPendingCoupons"].Value);
        }

        if (sefMode?.SignsInSef == true)
        {
            var (sefClient, sefError) = await SefClientForAsync(register, sefClients, sefMode.Mode);
            if (sefClient is null) return sefError!;
            try
            {
                var (sefRegisterId, linkError) = await LinkSefRegisterAsync(register, store, nui, sefClient, sefMode.Mode == SefMode.Local);
                if (linkError is not null) return linkError;
                var onboarded = await sefClient.OnboardRegisterAsync(sefRegisterId,
                    new Sef.Contracts.OnboardRegisterRequest(request.VerificationCode, request.BusinessName, request.ReplaceUnreadableKey), CancellationToken.None);
                if (StoreSefCertificate(register, onboarded, "AtkOnboarded") is not { } saved) return StatusCode(502, _localizer["PosCertificateInvalid"].Value);
                await _db.SaveChangesAsync();
                return Ok(new AtkOnboardResponse(saved.NotAfter, saved.Thumbprint));
            }
            catch (Exception ex) when (ex is SefProblemException or SefUnavailableException)
            {
                return SefOnboardingError(ex, register);
            }
        }

        // Generate ECDSA P-256 key and CSR.
        using var key = FiscalPki.GenerateKey();
        var csr = FiscalPki.CreateCsr(key, nui, (ulong)store.FiscalBranchNumber, (ulong)register.FiscalPosNumber, request.BusinessName);

        string protectedKey;
        try
        {
            protectedKey = keyProtector.Protect(key.ExportECPrivateKeyPem(), register.Id);
        }
        catch (FiscalKeyNotConfiguredException)
        {
            return StatusCode(503, _localizer["PosFiscalKeyUnavailable"].Value);
        }

        try
        {
            var signedCert = await atk.SignCsrAsync(new AtkSignCsrRequest(
                request.BusinessName, nui, (ulong)store.FiscalBranchNumber, request.VerificationCode,
                (ulong)register.FiscalPosNumber, applicationId, csr));

            // Store the certificate (public part).
            var (pubKey, _, notAfter, thumbprint) = FiscalPki.ReadCertificate(signedCert.SignedCertificate);
            pubKey.Dispose();
            if (register.CertificatePem is not null) ArchiveCertificate(register);
            register.CertificatePem = signedCert.SignedCertificate.Trim();
            register.CertificateThumbprint = thumbprint;
            register.CertificateNotAfter = notAfter;
            register.EncryptedPrivateKeyPem = protectedKey;
            StageFiscalEvent(register, "AtkOnboarded", $"thumbprint={thumbprint}; notAfter={notAfter:O}");

            await _db.SaveChangesAsync();
            return Ok(new AtkOnboardResponse(notAfter, thumbprint));
        }
        catch (AtkRejectedException ex)
        {
            return BadRequest(ex.Error);
        }
        catch (AtkUnavailableException ex)
        {
            return StatusCode(502, ex.Message);
        }
    }

    // Manual retry: re-send a rejected or pending coupon to ATK.
    [HttpPost("orders/{orderId:guid}/atk-retry", Name = "AtkRetryCoupon")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<AtkRetryResponse>> AtkRetry(Guid companyId, Guid orderId, [FromServices] FiscalHostedPolicy? hostedPolicy = null)
    {
        if (hostedPolicy?.SigningDisabled == true) return BadRequest(_localizer["FiscalHostedSigningDisabled"].Value);
        var docId = await _db.FiscalDocuments.Where(d => d.OrderId == orderId && d.CompanyId == companyId).Select(d => (Guid?)d.Id).FirstOrDefaultAsync();
        if (docId is null) return NotFound();
        if (!await _pos.TryBeginSendAsync(docId.Value)) return Conflict(_localizer["PosCouponBeingSent"].Value);
        try
        {
            var doc = await _db.FiscalDocuments.FirstAsync(d => d.Id == docId.Value);
            await _db.Entry(doc).ReloadAsync();
            if (doc.AtkStatus == AtkStatus.SefManaged) return Conflict(_localizer["PosSefManagedCoupon"].Value);
            if (doc.AtkStatus is AtkStatus.Accepted or AtkStatus.NotSent) return BadRequest("Coupon already accepted or not applicable.");
            var previous = doc.AtkStatus;
            doc.AtkStatus = AtkStatus.Pending;
            await _pos.TrySendToAtkAsync(doc);
            AuditController.Stage(_db, companyId, "FiscalDocument", doc.Id.ToString(), "AtkRetry", CurrentUserId.ToString(),
                $"couponId={doc.CouponId}; from={previous}; to={doc.AtkStatus}");
            await _db.SaveChangesAsync();
            return Ok(new AtkRetryResponse((int)doc.AtkStatus, doc.AtkTransactionNo, doc.AtkError));
        }
        finally
        {
            await _pos.EndSendAsync(docId.Value);
        }
    }

    [HttpPost("sef/sync", Name = "SyncSefCoupons")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<ActionResult<SefCouponSyncResponse>> SyncSefCoupons(Guid companyId, [FromServices] SefCredentialStore credentials,
        [FromServices] SefCouponSync? sync = null)
    {
        if (sync is null)
        {
            _logger.LogError("No SEF client is configured; the coupon sync of company {CompanyId} did not run", companyId);
            return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
        }
        try
        {
            await credentials.GetTokenAsync(companyId, CancellationToken.None);
        }
        catch (SefCredentialMissingException)
        {
            _logger.LogError("The coupon sync of company {CompanyId} did not run: no SEF credential", companyId);
            return StatusCode(502, _localizer["PosSefCredentialMissing"].Value);
        }
        catch (Exception ex) when (ex is FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
        {
            _logger.LogError("The coupon sync of company {CompanyId} did not run: the SEF credential cannot be decrypted", companyId);
            return StatusCode(503, _localizer["PosFiscalKeyUnavailable"].Value);
        }
        try
        {
            var (checkedCount, accepted, stillOpen) = await sync.RunAsync(companyId, SefCouponSync.BatchSize, CancellationToken.None);
            return Ok(new SefCouponSyncResponse(checkedCount, accepted, stillOpen));
        }
        catch (SefUnavailableException ex)
        {
            _logger.LogWarning("The SEF could not be reached during the coupon sync of company {CompanyId}: {Reason}", companyId, ex.Message);
            return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
        }
    }

    [HttpGet("sef/orphans", Name = "ListSefOrphanCoupons")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<ActionResult<List<SefOrphanCouponResponse>>> SefOrphans(Guid companyId, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromServices] SefClientFactory? clients = null)
    {
        if (clients is null)
        {
            _logger.LogError("No SEF client is configured; the orphan coupon report of company {CompanyId} did not run", companyId);
            return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
        }
        SefClient sef;
        try
        {
            sef = await clients.ForCompanyAsync(companyId, CancellationToken.None);
        }
        catch (SefCredentialMissingException)
        {
            return StatusCode(502, _localizer["PosSefCredentialMissing"].Value);
        }
        catch (Exception ex) when (ex is FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
        {
            return StatusCode(503, _localizer["PosFiscalKeyUnavailable"].Value);
        }
        var first = from ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-30));
        var last = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
        if (last < first || last.DayNumber - first.DayNumber > 400) return BadRequest(_localizer["PosReportPeriodInvalid"].Value);
        var start = new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(last.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var coupons = new List<Sef.Contracts.CouponListItem>();
        try
        {
            for (var windowStart = start; windowStart < end; windowStart = windowStart.AddDays(31))
            {
                var windowEnd = windowStart.AddDays(31) < end ? windowStart.AddDays(31) : end;
                for (var page = 1; ; page++)
                {
                    var listed = await sef.ListCouponsAsync(windowStart, windowEnd, page, 500, CancellationToken.None);
                    coupons.AddRange(listed.Items);
                    if (listed.Items.Count == 0 || page * listed.PageSize >= listed.Total) break;
                }
            }
        }
        catch (SefUnavailableException ex)
        {
            _logger.LogWarning("The SEF could not be reached for the orphan coupon report of company {CompanyId}: {Reason}", companyId, ex.Message);
            return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
        }
        catch (SefProblemException ex)
        {
            _logger.LogError("The SEF refused the coupon list of company {CompanyId}: {Code} ({Status})", companyId, ex.Code, ex.Status);
            return StatusCode(502, _localizer["PosSefRefused"].Value);
        }
        var real = coupons.Where(c => c.Kind != nameof(Sef.Contracts.CouponKind.Training)).ToList();
        var ids = real.Select(c => c.CouponId).Distinct().ToList();
        var known = (await (from d in _db.FiscalDocuments.AsNoTracking()
                            join o in _db.PosOrders.AsNoTracking() on d.OrderId equals o.Id
                            where d.CompanyId == companyId && d.Type != FiscalDocumentType.Training && ids.Contains(d.CouponId)
                            select new { d.CouponId, d.RegisterId, o.ClientUuid, d.Type }).ToListAsync())
            .Select(d => (d.CouponId, PosService.SefIdempotencyKey(d.RegisterId, d.ClientUuid, PosService.SefKind(d.Type)))).ToHashSet();
        return Ok(real.Where(c => !known.Contains((c.CouponId, c.IdempotencyKey)))
            .Select(c => new SefOrphanCouponResponse(c.IdempotencyKey, c.CouponId, c.IssuedAt.UtcDateTime, c.State.ToString(), c.Kind)).ToList());
    }

    private async Task<ActionResult<RegisterResponse>> SaveCertificateThroughSefAsync(PosRegister register, string certificatePem, SefClient sef)
    {
        if (register.SefRegisterId is not { } sefRegisterId) return BadRequest(_localizer["PosSefRegisterNotLinked"].Value);
        try
        {
            var saved = await sef.UploadCertificateAsync(sefRegisterId, new Sef.Contracts.UploadCertificateRequest(certificatePem), CancellationToken.None);
            if (StoreSefCertificate(register, saved, "CertificateSaved") is null) return StatusCode(502, _localizer["PosCertificateInvalid"].Value);
        }
        catch (Exception ex) when (ex is SefProblemException or SefUnavailableException)
        {
            return SefOnboardingError(ex, register, certificateUpload: true);
        }
        await _db.SaveChangesAsync();
        return Ok(await RegisterResponseAsync(register));
    }

    private async Task<(SefClient? Client, ObjectResult? Error)> SefClientForAsync(PosRegister register, SefClientFactory? sefClients, SefMode mode)
    {
        if (sefClients is null) return (null, SefClientMissing(register, mode));
        try
        {
            return (await sefClients.ForCompanyAsync(register.CompanyId, CancellationToken.None), null);
        }
        catch (SefCredentialMissingException)
        {
            _logger.LogError("Register {RegisterId} was not onboarded: company {CompanyId} has no SEF credential", register.Id, register.CompanyId);
            return (null, StatusCode(502, _localizer["PosSefCredentialMissing"].Value));
        }
        catch (Exception ex) when (ex is FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
        {
            _logger.LogError("Register {RegisterId} was not onboarded: the SEF credential of company {CompanyId} cannot be decrypted", register.Id, register.CompanyId);
            return (null, StatusCode(503, _localizer["PosFiscalKeyUnavailable"].Value));
        }
    }

    private ObjectResult SefClientMissing(PosRegister register, SefMode mode)
    {
        _logger.LogError("Sef:Mode is {Mode} but no SEF client is configured; register {RegisterId} of company {CompanyId} was not onboarded",
            mode, register.Id, register.CompanyId);
        return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
    }

    private async Task<(Guid Id, ObjectResult? Error)> LinkSefRegisterAsync(PosRegister register, Store store, ulong nui, SefClient sef, bool localSef)
    {
        if (localSef)
        {
            try
            {
                await sef.BindLocalTenantAsync(register.CompanyId, CancellationToken.None);
            }
            catch (SefProblemException ex) when (ex.Code == SefProblemCodes.TenantTaken)
            {
                _logger.LogError("The fiscal service on this PC belongs to another company; register {RegisterId} of company {CompanyId} was not linked",
                    register.Id, register.CompanyId);
                return (Guid.Empty, Conflict(_localizer["PosSefLocalTenantTaken"].Value));
            }
        }
        return await LinkBoundSefRegisterAsync(register, store, nui, sef, localSef);
    }

    private async Task<(Guid Id, ObjectResult? Error)> LinkBoundSefRegisterAsync(PosRegister register, Store store, ulong nui, SefClient sef, bool localSef)
    {
        var first = PosService.CouponIdFor(store.FiscalBranchNumber, register.FiscalPosNumber, 1);
        var last = PosService.CouponIdFor(store.FiscalBranchNumber, register.FiscalPosNumber, 9_999_999_999L);
        var couponIdFloor = await _db.FiscalDocuments.Where(d => d.CompanyId == register.CompanyId && d.CouponId >= first && d.CouponId <= last)
            .MaxAsync(d => (long?)d.CouponId);
        var local = PosService.LocalTime(DateTime.UtcNow).Date;
        var day = PosService.UtcFromLocal(local);
        var next = PosService.UtcFromLocal(local.AddDays(1));
        var dailyFloor = await _db.FiscalDocuments
            .Where(d => d.CompanyId == register.CompanyId && d.RegisterId == register.Id && d.IssuedAt >= day && d.IssuedAt < next)
            .MaxAsync(d => (int?)d.DailyNumber);
        if (register.SefRegisterId is { } linked)
        {
            if (couponIdFloor is not { } floor)
            {
                if (register.SefCouponIdFloor is null)
                {
                    register.SefCouponIdFloor = 0;
                    await _db.SaveChangesAsync();
                }
                return (linked, null);
            }
            var held = (await sef.ListRegistersAsync(CancellationToken.None)).FirstOrDefault(r => r.Id == linked)?.CouponIdFloor ?? 0;
            if (floor <= held)
            {
                register.SefCouponIdFloor = Math.Max(register.SefCouponIdFloor ?? 0, held);
                await _db.SaveChangesAsync();
                return (linked, null);
            }
            try
            {
                await sef.SetNumberingFloorAsync(linked, new Sef.Contracts.NumberingFloorRequest(floor, dailyFloor ?? 0, DateOnly.FromDateTime(local)),
                    CancellationToken.None);
                StageFiscalEvent(register, "SefNumberingFloorRaised", $"sefRegisterId={linked}; couponIdFloor={floor}");
            }
            catch (SefProblemException ex) when (ex.Status == StatusCodes.Status409Conflict && ex.Code == SefProblemCodes.NumberingFloorBelowRange)
            {
                _logger.LogInformation("The SEF already issued coupons above {CouponIdFloor} for register {RegisterId} of company {CompanyId}; its numbering is ahead of PAKO",
                    floor, register.Id, register.CompanyId);
            }
            catch (SefProblemException ex) when (ex.Status == StatusCodes.Status409Conflict)
            {
                _logger.LogError("The SEF refused to raise the numbering floor of register {RegisterId} of company {CompanyId} to {CouponIdFloor}: {Code} {Message}",
                    register.Id, register.CompanyId, floor, ex.Code, ex.Message);
                return (linked, StatusCode(502, _localizer["PosSefRefused"].Value));
            }
            register.SefCouponIdFloor = Math.Max(register.SefCouponIdFloor ?? 0, floor);
            await _db.SaveChangesAsync();
            return (linked, null);
        }
        SefRegisterResponse created;
        try
        {
            created = await sef.CreateRegisterAsync(new Sef.Contracts.CreateRegisterRequest(store.FiscalBranchNumber, register.FiscalPosNumber, nui,
                register.FiscalizationNumber?.Trim() ?? string.Empty, store.Location, couponIdFloor, dailyFloor,
                dailyFloor is null ? null : DateOnly.FromDateTime(local)), CancellationToken.None);
        }
        catch (SefProblemException ex) when (ex.Code == SefProblemCodes.RegisterExists && localSef)
        {
            var existing = (await sef.ListRegistersAsync(CancellationToken.None))
                .FirstOrDefault(r => r.IsActive && r.Branch == store.FiscalBranchNumber && r.Pos == register.FiscalPosNumber);
            if (existing is null)
            {
                _logger.LogError("The fiscal service on this PC holds an inactive register for register {RegisterId} of company {CompanyId}; it was not linked",
                    register.Id, register.CompanyId);
                return (Guid.Empty, Conflict(_localizer["PosSefRegisterConflict"].Value));
            }
            register.SefRegisterId = existing.Id;
            register.SefCouponIdFloor = Math.Max(register.SefCouponIdFloor ?? 0, existing.CouponIdFloor ?? 0);
            StageFiscalEvent(register, "SefRegisterAdopted", $"sefRegisterId={existing.Id}");
            await _db.SaveChangesAsync();
            return await LinkBoundSefRegisterAsync(register, store, nui, sef, localSef);
        }
        catch (SefProblemException ex) when (ex.Code == SefProblemCodes.RegisterExists)
        {
            _logger.LogError("The SEF already holds a register for register {RegisterId} of company {CompanyId} (branch/POS taken); it was not linked",
                register.Id, register.CompanyId);
            return (Guid.Empty, Conflict(_localizer["PosSefRegisterConflict"].Value));
        }
        register.SefRegisterId = created.Id;
        register.SefCouponIdFloor = Math.Max(created.CouponIdFloor ?? 0, couponIdFloor ?? 0);
        StageFiscalEvent(register, "SefRegisterLinked", $"sefRegisterId={created.Id}");
        await _db.SaveChangesAsync();
        return (created.Id, null);
    }

    private (DateTime NotAfter, string Thumbprint)? StoreSefCertificate(PosRegister register, SefRegisterResponse saved, string action)
    {
        if (string.IsNullOrWhiteSpace(saved.CertificatePem) || saved.CertificatePem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)) return null;
        DateTime notAfter;
        string thumbprint;
        try
        {
            var (publicKey, _, until, print) = FiscalPki.ReadCertificate(saved.CertificatePem);
            publicKey.Dispose();
            (notAfter, thumbprint) = (until, print);
        }
        catch (Exception ex) when (ex is FiscalCouponException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return null;
        }
        if (register.CertificatePem is not null && register.CertificateThumbprint != thumbprint) ArchiveCertificate(register);
        register.CertificatePem = saved.CertificatePem.Trim();
        register.CertificateThumbprint = thumbprint;
        register.CertificateNotAfter = notAfter;
        StageFiscalEvent(register, action, $"thumbprint={thumbprint}; notAfter={notAfter:O}; sefRegisterId={register.SefRegisterId}");
        return (notAfter, thumbprint);
    }

    private ObjectResult SefOnboardingError(Exception error, PosRegister register, bool certificateUpload = false)
    {
        if (error is not SefProblemException ex)
        {
            _logger.LogWarning("The SEF could not be reached while onboarding register {RegisterId}: {Reason}", register.Id, error.Message);
            return StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value);
        }
        _logger.LogWarning("The SEF refused onboarding of register {RegisterId}: {Code} ({Status}) {Message}", register.Id, ex.Code, ex.Status, ex.Message);
        return ex.Code switch
        {
            SefProblemCodes.KeyUnavailable => StatusCode(503, _localizer["PosFiscalKeyUnavailable"].Value),
            SefProblemCodes.PendingCoupons => BadRequest(_localizer["PosReonboardPendingCoupons"].Value),
            SefProblemCodes.AtkRejected when ex.Status == StatusCodes.Status422UnprocessableEntity => StatusCode(502, _localizer["PosCertificateKeyMismatch"].Value),
            SefProblemCodes.OnboardingInProgress => Conflict(_localizer["PosSefOnboardingInProgress"].Value),
            SefProblemCodes.KeyUnreadable => Conflict(_localizer["PosSefKeyUnreadable"].Value),
            SefProblemCodes.RegisterExists => Conflict(_localizer["PosSefRegisterAlreadyOnboarded"].Value),
            SefProblemCodes.CertificateExpired => BadRequest(_localizer["PosCertificateExpired"].Value),
            SefProblemCodes.Unauthorized or SefProblemCodes.Forbidden => StatusCode(502, _localizer["PosSefCredentialRefused"].Value),
            SefProblemCodes.NotFound => BadRequest(_localizer["PosSefRegisterNotLinked"].Value),
            SefProblemCodes.AtkRejected => BadRequest(_localizer["PosSefAtkRejected"].Value),
            SefProblemCodes.Validation when certificateUpload => BadRequest(_localizer["PosCertificateInvalid"].Value),
            _ when ex.Status >= 500 => StatusCode(503, _localizer["PosSefOnboardingUnavailable"].Value),
            _ => BadRequest(_localizer["PosSefOnboardingRefused"].Value),
        };
    }

    private void ArchiveCertificate(PosRegister register)
    {
        _db.PosRegisterCertificateHistory.Add(new PosRegisterCertificateHistory
        {
            Id = Guid.NewGuid(), CompanyId = register.CompanyId, RegisterId = register.Id, CertificatePem = register.CertificatePem!,
            CertificateThumbprint = register.CertificateThumbprint, CertificateNotAfter = register.CertificateNotAfter,
            ReplacedAt = DateTime.UtcNow, ReplacedByUserId = CurrentUserId,
        });
    }

    private void StageFiscalEvent(PosRegister register, string action, string changes) =>
        AuditController.Stage(_db, register.CompanyId, "PosRegister", register.Id.ToString(), action, CurrentUserId.ToString(), changes);

    // ---- Fiscal exports (T12: Doc 4 Art. 26 §7) and fiscal report (T20: Art. 25) ----

    [ProducesXlsx]
    [HttpGet("fiscal/transmission-log/export", Name = "ExportFiscalTransmissionLog")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<IActionResult> ExportTransmissionLog(Guid companyId, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] Guid? registerId = null)
    {
        var query = _db.FiscalTransmissionLogs.Where(l => l.CompanyId == companyId);
        if (from is { } f) query = query.Where(l => l.Timestamp >= f.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (to is { } t) query = query.Where(l => l.Timestamp < t.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (registerId is { } rid) query = query.Where(l => l.RegisterId == rid);
        var rows = await query.OrderBy(l => l.Timestamp).Take(10_000).ToListAsync();
        var headers = new[] { "Timestamp", "CouponId", "CouponTotal", "Result", "HttpStatus", "Message", "DurationMs", "Attempt" };
        var data = rows.Select(r => (IReadOnlyList<object?>)new object?[]
        {
            r.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"), r.CouponId, r.CouponTotal, r.Result.ToString(),
            r.HttpStatus, r.AtkMessage, r.DurationMs, r.AttemptNumber,
        }).ToList();
        return File(ExcelExportService.BuildWorkbook("Transmission Log", headers, data), ExcelExportService.XlsxContentType, $"fiscal-transmission-log-{DateTime.UtcNow:yyyyMMdd}.xlsx");
    }

    [HttpGet("fiscal/transmission-log/csv", Name = "ExportFiscalTransmissionLogCsv")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<IActionResult> ExportTransmissionLogCsv(Guid companyId, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] Guid? registerId = null)
    {
        var query = _db.FiscalTransmissionLogs.Where(l => l.CompanyId == companyId);
        if (from is { } f) query = query.Where(l => l.Timestamp >= f.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (to is { } t) query = query.Where(l => l.Timestamp < t.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (registerId is { } rid) query = query.Where(l => l.RegisterId == rid);
        var rows = await query.OrderBy(l => l.Timestamp).Take(10_000).ToListAsync();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Timestamp,CouponId,CouponTotal,Result,HttpStatus,Message,DurationMs,Attempt");
        foreach (var r in rows)
            sb.AppendLine($"{r.Timestamp:yyyy-MM-dd HH:mm:ss},{r.CouponId},{r.CouponTotal},{r.Result},{r.HttpStatus},\"{EscCsv(r.AtkMessage)}\",{r.DurationMs},{r.AttemptNumber}");
        return File(System.Text.Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"fiscal-transmission-log-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpGet("fiscal/unsent/csv", Name = "ExportUnsentCouponsCsv")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<IActionResult> ExportUnsentCouponsCsv(Guid companyId, [FromQuery] Guid? registerId = null)
    {
        var query = _db.FiscalDocuments.Where(d => d.CompanyId == companyId && d.AtkStatus != AtkStatus.Accepted && d.AtkStatus != AtkStatus.NotSent);
        if (registerId is { } rid) query = query.Where(d => d.RegisterId == rid);
        var docs = await query.OrderBy(d => d.IssuedAt).Take(10_000).ToListAsync();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("CouponId,IssuedAt,Type,AtkStatus,Attempts,AtkError,SendBy,DailyNumber");
        foreach (var d in docs)
            sb.AppendLine($"{d.CouponId},{d.IssuedAt:yyyy-MM-dd HH:mm:ss},{d.Type},{d.AtkStatus},{d.Attempts},\"{EscCsv(d.AtkError)}\",{d.SendBy:yyyy-MM-dd HH:mm:ss},{d.DailyNumber}");
        return File(System.Text.Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"unsent-coupons-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpGet("fiscal/report", Name = "GetFiscalReport")]
    [RequireCompanyAccess(adminOnly: true, module: AccessModule.Pos)]
    public async Task<ActionResult<FiscalReportResponse>> FiscalReport(Guid companyId,
        [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] Guid? storeId = null, [FromQuery] Guid? registerId = null)
    {
        var f = from ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-30));
        var t = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var fromUtc = f.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = t.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var docsQuery = _db.FiscalDocuments.AsNoTracking()
            .Where(d => d.CompanyId == companyId && d.IssuedAt >= fromUtc && d.IssuedAt < toUtc && d.Type != FiscalDocumentType.Training);
        if (registerId is { } rid2) docsQuery = docsQuery.Where(d => d.RegisterId == rid2);
        if (storeId is { } sid)
        {
            var registerIds = await _db.PosRegisters.AsNoTracking().Where(r => r.StoreId == sid).Select(r => r.Id).ToListAsync();
            docsQuery = docsQuery.Where(d => registerIds.Contains(d.RegisterId));
        }
        var docs = await docsQuery.ToListAsync();
        var orderIds = docs.Select(d => d.OrderId).ToHashSet();
        var lines = await _db.PosOrderLines.AsNoTracking().Where(l => orderIds.Contains(l.OrderId)).ToListAsync();
        var payments = await _db.PosPayments.AsNoTracking().Where(p => orderIds.Contains(p.OrderId)).ToListAsync();
        var methodNames = await _db.PaymentMethods.AsNoTracking().Where(m => m.CompanyId == companyId).ToDictionaryAsync(m => m.Id, m => m.Name);
        var orders = await _db.PosOrders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id);
        var taxRows = lines.GroupBy(l => (l.TaxLetter, l.TaxRate)).OrderBy(g => g.Key.TaxLetter)
            .Select(g => { var signed = g.Select(l => { var o = orders.GetValueOrDefault(l.OrderId); var sign = o?.Kind == PosOrderKind.Sale ? 1m : -1m; return (l, sign); }); return new ReportTaxRow(g.Key.TaxLetter, g.Key.TaxRate, signed.Sum(x => x.l.Gross * x.sign), signed.Sum(x => x.l.Net * x.sign), signed.Sum(x => x.l.Tax * x.sign)); }).ToList();
        var paymentRows = payments.GroupBy(p => p.PaymentMethodId).Select(g => new FiscalReportPaymentRow(methodNames.GetValueOrDefault(g.Key) ?? "?", g.Sum(p => p.Amount), g.Count())).ToList();
        var grossTotal = docs.Sum(d => { var o = orders.GetValueOrDefault(d.OrderId); return o is null ? 0 : (o.Kind == PosOrderKind.Sale ? o.Total : -o.Total); });
        var totalTax = docs.Sum(d => { var o = orders.GetValueOrDefault(d.OrderId); return o is null ? 0 : (o.Kind == PosOrderKind.Sale ? o.TotalTax : -o.TotalTax); });
        return Ok(new FiscalReportResponse(f, t, docs.Count, docs.Count(d => d.Type == FiscalDocumentType.Sale), docs.Count(d => d.Type == FiscalDocumentType.Return),
            docs.Count(d => d.Type == FiscalDocumentType.Cancel), grossTotal, totalTax, grossTotal - totalTax,
            docs.Sum(d => orders.GetValueOrDefault(d.OrderId)?.TotalDiscount ?? 0), taxRows, paymentRows,
            docs.Count(d => d.AtkStatus == AtkStatus.Accepted), docs.Count(d => d.AtkStatus is AtkStatus.Pending or AtkStatus.SefManaged), docs.Count(d => d.AtkStatus == AtkStatus.Rejected),
            docs.Min(d => (long?)d.CouponId), docs.Max(d => (long?)d.CouponId)));
    }

    private static string EscCsv(string? s) => s?.Replace("\"", "\"\"") ?? "";

    private async Task<string?> ValidateRegisterAsync(Guid companyId, Guid? id, SaveRegisterRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Code) || string.IsNullOrWhiteSpace(r.Name)) return _localizer["PosStoreFieldsRequired"].Value;
        if (r.FiscalPosNumber is < 1 or > 999) return _localizer["PosBranchNumberInvalid"].Value;
        if (!await _db.PosStores.AnyAsync(s => s.Id == r.StoreId && s.CompanyId == companyId)) return _localizer["PosStoreNotFound"].Value;
        if (await _db.PosRegisters.AnyAsync(x => x.CompanyId == companyId && x.Id != id
                && (x.Code == r.Code.Trim().ToUpper() || (x.StoreId == r.StoreId && x.FiscalPosNumber == r.FiscalPosNumber))))
        {
            return _localizer["PosRegisterTaken"].Value;
        }
        if (!await _db.Accounts.AnyAsync(a => a.Id == r.CashAccountId && a.CompanyId == companyId && a.AccountSubType == Domain.Ledger.AccountSubType.Cash && a.IsActive))
        {
            return _localizer["PosCashAccountInvalid"].Value;
        }
        if (r.FiscalMode == FiscalMode.Pef) return _localizer["PosFiscalModeUnsupported"].Value;
        return null;
    }

    private static void Apply(PosRegister r, SaveRegisterRequest q)
    {
        r.StoreId = q.StoreId;
        r.Code = q.Code.Trim().ToUpperInvariant();
        r.Name = q.Name.Trim();
        r.Profile = q.Profile;
        r.FiscalMode = q.FiscalMode;
        r.FiscalPosNumber = q.FiscalPosNumber;
        r.CashAccountId = q.CashAccountId;
        r.FiscalizationNumber = string.IsNullOrWhiteSpace(q.FiscalizationNumber) ? null : q.FiscalizationNumber.Trim();
        r.IsActive = q.IsActive;
    }

    private async Task<RegisterResponse> RegisterResponseAsync(PosRegister r)
    {
        var store = await _db.PosStores.AsNoTracking().Where(s => s.Id == r.StoreId).Select(s => s.Name).FirstOrDefaultAsync() ?? "?";
        var open = await _db.PosSessions.AsNoTracking().Where(s => s.RegisterId == r.Id && s.State == PosSessionState.Open).Select(s => (Guid?)s.Id).FirstOrDefaultAsync();
        return new RegisterResponse(r.Id, r.StoreId, store, r.Code, r.Name, r.Profile, r.FiscalMode, r.FiscalPosNumber, r.FiscalizationNumber,
            r.CashAccountId, r.IsActive, r.CertificateNotAfter, open, _pos.SefManages(r));
    }

    // ---- The till ----

    // Everything the till needs to start: the register, its store, the open session, the tenders.
    [HttpGet("registers/{registerId:guid}/bootstrap", Name = "GetPosBootstrap")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PosBootstrapResponse>> Bootstrap(Guid companyId, Guid registerId)
    {
        var register = await _db.PosRegisters.AsNoTracking().FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstAsync(s => s.Id == register.StoreId);
        var company = await _db.Companies.AsNoTracking().FirstAsync(c => c.Id == companyId);
        var session = await _db.PosSessions.AsNoTracking().FirstOrDefaultAsync(s => s.RegisterId == registerId && s.State == PosSessionState.Open);
        var tenders = await _db.PaymentMethods.AsNoTracking().Where(m => m.CompanyId == companyId).OrderBy(m => m.Kind).ThenBy(m => m.Name)
            .Select(m => new PosTenderResponse(m.Id, m.Name, m.Kind)).ToListAsync();
        var nui = PosService.BusinessIdOf(company);
        return Ok(new PosBootstrapResponse(await RegisterResponseAsync(register), ToResponse(store),
            session is null ? null : await SessionSummaryAsync(session, register.Code), tenders, PosService.CashLimitB2C,
            company.Name, company.FiscalNumber, company.VatNumber,
            Nui: nui > 0 ? nui.ToString() : null, CompanyPhone: company.Phone));
    }

    // The sellable catalogue for the till's store: price from the store's price list (then the
    // company list, then the item), barcodes, VAT letter (D11 caches this offline).
    [HttpGet("registers/{registerId:guid}/catalog", Name = "GetPosCatalog")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<PosCatalogItemResponse>>> Catalog(Guid companyId, Guid registerId)
    {
        var register = await _db.PosRegisters.AsNoTracking().FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstAsync(s => s.Id == register.StoreId);
        return Ok(await CatalogAsync(companyId, store, null));
    }

    // The catalogue entries for a store (all sellable items, or just these).
    private async Task<List<PosCatalogItemResponse>> CatalogAsync(Guid companyId, Store store, IReadOnlyCollection<Guid>? itemIds)
    {
        // A variant template isn't sold itself; its variants are.
        var query = _db.Items.AsNoTracking().Include(i => i.Barcodes).Where(i => i.CompanyId == companyId && !i.IsVariantTemplate);
        if (itemIds is not null) query = query.Where(i => itemIds.Contains(i.Id));
        var items = await query.OrderBy(i => i.Code).ToListAsync();
        var labels = await ItemVariantsController.VariantLabelsAsync(_db, items.Where(i => i.VariantOfItemId != null).Select(i => i.Id).ToList());
        var prices = (await _prices.ResolveAsync(companyId, store.WarehouseId, DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow)),
                items.Select(i => i.Id).ToList(), store.PriceListId))
            .ToDictionary(p => p.ItemId, p => p.Price);
        var taxes = await _db.TaxDefinitions.AsNoTracking().Where(t => t.CompanyId == companyId).ToDictionaryAsync(t => t.Id);
        var result = new List<PosCatalogItemResponse>();
        foreach (var i in items)
        {
            var tax = i.DefaultTaxDefinitionId is { } t ? taxes.GetValueOrDefault(t) : null;
            // The same letter the order will record; a VAT code the coupon can't carry (a purchase-only
            // or inactive code, or a rate with no letter) leaves the item off the till.
            if (tax is not null && !PosService.IsSalesVat(tax)) continue;
            if (PosService.LetterFor(tax) is not { } letter) continue;
            result.Add(new PosCatalogItemResponse(i.Id, i.Code, i.Name, i.Unit, i.SalesUnit, i.SalesUnitFactor,
                i.Barcodes.Select(b => b.Barcode).ToList(), prices.TryGetValue(i.Id, out var p) ? p : null, tax?.Id, letter, tax?.Rate ?? 0m,
                i.TrackInventory, i.TrackLots, i.CategoryId, i.Plu, i.SellByWeight, i.OpenPrice, i.MinimumAge, i.DepositItemId,
                i.TrackSerials, i.VariantOfItemId, labels.GetValueOrDefault(i.Id), i.IsBookable, i.DurationMinutes, i.PackageServiceItemId,
                i.PackageSessions, i.MembershipDays, i.ActiveIngredient, i.IsPrescriptionOnly, i.IsControlled, i.MaxRetailPrice));
        }
        return result;
    }

    // P2: what a scanned or typed code is — an item barcode, an item code, a PLU, or an in-store 2x
    // label carrying a weight, a price or a quantity (EAN-13 check digit verified).
    [HttpGet("registers/{registerId:guid}/scan", Name = "ScanPosCode")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PosScanResponse>> Scan(Guid companyId, Guid registerId, [FromQuery] string code)
    {
        var register = await _db.PosRegisters.AsNoTracking().FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstAsync(s => s.Id == register.StoreId);
        code = (code ?? "").Trim();
        if (code.Length == 0) return NotFound();

        async Task<ActionResult<PosScanResponse>> Found(Guid itemId, string match, decimal? quantity = null, decimal? unitPrice = null)
        {
            var entry = (await CatalogAsync(companyId, store, new[] { itemId })).FirstOrDefault();
            return entry is null ? NotFound() : Ok(new PosScanResponse(entry, match, quantity, unitPrice));
        }

        var byBarcode = await _db.ItemBarcodes.AsNoTracking().Where(b => b.Barcode == code && _db.Items.Any(i => i.Id == b.ItemId && i.CompanyId == companyId))
            .Select(b => (Guid?)b.ItemId).FirstOrDefaultAsync();
        if (byBarcode is { } barcodeItem) return await Found(barcodeItem, "barcode");

        // P7: a GS1 DataMatrix (medicine packs): the GTIN finds the item; lot, expiry and serial come along.
        if (Gs1.Parse(code) is { } gs1)
        {
            var candidates = Gs1.Candidates(gs1.Gtin);
            var gtinItem = await _db.ItemBarcodes.AsNoTracking()
                .Where(b => candidates.Contains(b.Barcode) && _db.Items.Any(i => i.Id == b.ItemId && i.CompanyId == companyId))
                .Select(b => (Guid?)b.ItemId).FirstOrDefaultAsync();
            if (gtinItem is null) return NotFound();
            var entry = (await CatalogAsync(companyId, store, new[] { gtinItem.Value })).FirstOrDefault();
            return entry is null ? NotFound() : Ok(new PosScanResponse(entry, "gs1", null, null, gs1.Lot, gs1.Expiry, gs1.Serial));
        }

        // The company's active rules; with none active, the defaults.
        var rules = await _db.PosBarcodeRules.AsNoTracking().Where(r => r.CompanyId == companyId && r.IsActive).ToListAsync();
        if (BarcodeScanner.Decode(code, rules.Count > 0 ? rules : BarcodeScanner.Defaults) is { } decoded)
        {
            var labelled = await ItemByPluAsync(companyId, decoded.Plu);
            if (labelled is null) return NotFound();
            return decoded.Rule.Kind switch
            {
                BarcodeRuleKind.Weight => await Found(labelled.Value, "weight", quantity: decoded.Value),
                BarcodeRuleKind.Price => await Found(labelled.Value, "price", quantity: 1m, unitPrice: decoded.Value),
                _ => await Found(labelled.Value, "quantity", quantity: decoded.Value),
            };
        }

        if (code.All(char.IsAsciiDigit))
        {
            if (await ItemByPluAsync(companyId, code.TrimStart('0')) is { } pluItem) return await Found(pluItem, "plu");
            if (int.TryParse(code, out var number)
                && await _db.Items.AsNoTracking().Where(i => i.CompanyId == companyId && i.Code == number).Select(i => (Guid?)i.Id).FirstOrDefaultAsync() is { } coded)
            {
                return await Found(coded, "code");
            }
        }
        return NotFound();
    }

    // PLUs are compared without leading zeros (scales pad them).
    private async Task<Guid?> ItemByPluAsync(Guid companyId, string plu)
    {
        var key = plu.TrimStart('0');
        if (key.Length == 0) key = "0";
        var candidates = await _db.Items.AsNoTracking().Where(i => i.CompanyId == companyId && i.Plu != null)
            .Select(i => new { i.Id, i.Plu }).ToListAsync();
        return candidates.FirstOrDefault(i => (i.Plu!.TrimStart('0') is { Length: > 0 } t ? t : "0") == key)?.Id;
    }

    // P2: the warranty desk — what a serial number (IMEI) is and whether it is still under warranty.
    [HttpGet("serials/{serial}", Name = "LookupPosSerial")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<SerialLookupResponse>>> Serial(Guid companyId, string serial)
    {
        var key = serial.Trim();
        var today = DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow));
        var rows = await (from s in _db.ItemSerials.AsNoTracking()
                          join i in _db.Items.AsNoTracking() on s.ItemId equals i.Id
                          join o in _db.PosOrders.AsNoTracking() on s.SoldOrderId equals o.Id into orders
                          from o in orders.DefaultIfEmpty()
                          where s.CompanyId == companyId && s.Serial == key
                          select new { s, i.Name, OrderNumber = o != null ? o.Number : null }).ToListAsync();
        if (rows.Count == 0) return NotFound();
        return Ok(rows.Select(r => new SerialLookupResponse(r.s.ItemId, r.Name, r.s.Serial, r.s.Status, r.s.SoldAt, r.s.SoldOrderId, r.OrderNumber,
            r.s.WarrantyUntil, r.s.Status == Pako.Domain.Inventory.ItemSerialStatus.Sold && r.s.WarrantyUntil is { } until && until >= today)).ToList());
    }

    // ---- P2: in-store barcode rules ----

    [HttpGet("barcode-rules", Name = "ListPosBarcodeRules")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<BarcodeRuleResponse>>> BarcodeRules(Guid companyId) =>
        Ok(await _db.PosBarcodeRules.AsNoTracking().Where(r => r.CompanyId == companyId).OrderBy(r => r.Prefix)
            .Select(r => new BarcodeRuleResponse(r.Id, r.Prefix, r.Kind, r.ItemDigits, r.ValueDigits, r.ValueDecimals, r.IsActive)).ToListAsync());

    [HttpPost("barcode-rules", Name = "CreatePosBarcodeRule")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    [ProducesResponseType(typeof(BarcodeRuleResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<BarcodeRuleResponse>> CreateBarcodeRule(Guid companyId, SaveBarcodeRuleRequest request)
    {
        var rule = new BarcodeRule { Id = Guid.NewGuid(), CompanyId = companyId };
        if (await ApplyBarcodeRuleAsync(companyId, rule, request) is { } error) return BadRequest(error);
        _db.PosBarcodeRules.Add(rule);
        await _db.SaveChangesAsync();
        return StatusCode(StatusCodes.Status201Created, new BarcodeRuleResponse(rule.Id, rule.Prefix, rule.Kind, rule.ItemDigits, rule.ValueDigits, rule.ValueDecimals, rule.IsActive));
    }

    [HttpPut("barcode-rules/{ruleId:guid}", Name = "UpdatePosBarcodeRule")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<BarcodeRuleResponse>> UpdateBarcodeRule(Guid companyId, Guid ruleId, SaveBarcodeRuleRequest request)
    {
        var rule = await _db.PosBarcodeRules.FirstOrDefaultAsync(r => r.Id == ruleId && r.CompanyId == companyId);
        if (rule is null) return NotFound();
        if (await ApplyBarcodeRuleAsync(companyId, rule, request) is { } error) return BadRequest(error);
        await _db.SaveChangesAsync();
        return Ok(new BarcodeRuleResponse(rule.Id, rule.Prefix, rule.Kind, rule.ItemDigits, rule.ValueDigits, rule.ValueDecimals, rule.IsActive));
    }

    private async Task<string?> ApplyBarcodeRuleAsync(Guid companyId, BarcodeRule rule, SaveBarcodeRuleRequest r)
    {
        var candidate = new BarcodeRule { Prefix = (r.Prefix ?? "").Trim(), Kind = r.Kind, ItemDigits = r.ItemDigits, ValueDigits = r.ValueDigits,
            ValueDecimals = r.ValueDecimals, IsActive = r.IsActive };
        if (!BarcodeScanner.ValidLayout(candidate)) return _localizer["PosBarcodeRuleInvalid"].Value;
        if (await _db.PosBarcodeRules.AnyAsync(x => x.CompanyId == companyId && x.Prefix == candidate.Prefix && x.Id != rule.Id))
        {
            return _localizer["PosBarcodeRuleTaken"].Value;
        }
        (rule.Prefix, rule.Kind, rule.ItemDigits, rule.ValueDigits, rule.ValueDecimals, rule.IsActive) =
            (candidate.Prefix, candidate.Kind, candidate.ItemDigits, candidate.ValueDigits, candidate.ValueDecimals, candidate.IsActive);
        return null;
    }

    [HttpPost("registers/{registerId:guid}/quote", Name = "QuotePosBasket")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PosQuoteResponse>> Quote(Guid companyId, Guid registerId, PosQuoteRequest request)
    {
        var register = await _db.PosRegisters.AsNoTracking().FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        var store = await _db.PosStores.AsNoTracking().FirstAsync(s => s.Id == register.StoreId);
        var company = await _db.Companies.AsNoTracking().FirstAsync(c => c.Id == companyId);
        try
        {
            return Ok(await _pos.QuoteAsync(company, store, request));
        }
        catch (Exception ex) when (ex is PosException or ArgumentException)
        {
            return BadRequest(ex.Message);
        }
    }

    // ---- Sessions ----

    [HttpPost("registers/{registerId:guid}/sessions", Name = "OpenPosSession")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    [ProducesResponseType(typeof(SessionSummaryResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<SessionSummaryResponse>> OpenSession(Guid companyId, Guid registerId, OpenSessionRequest request,
        [FromServices] Pako.Api.Services.Sync.MasterPullSignal? masterPull = null)
    {
        if (await TillPinMissingAsync(companyId) is { } noPin) return noPin;
        var register = await _db.PosRegisters.FirstOrDefaultAsync(r => r.Id == registerId && r.CompanyId == companyId);
        if (register is null) return NotFound();
        try
        {
            var session = await _pos.OpenSessionAsync(companyId, register, request.OpeningFloat, CurrentUserId);
            await _db.SaveChangesAsync();
            masterPull?.Notify();
            return StatusCode(StatusCodes.Status201Created, await SessionSummaryAsync(session, register.Code));
        }
        catch (PosException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DbUpdateException)
        {
            // Two tills raced to open the same register: the unique "one open session" index won.
            return BadRequest(_localizer["PosSessionAlreadyOpen"].Value);
        }
    }

    [HttpGet("sessions", Name = "ListPosSessions")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PaginatedResponse<SessionSummaryResponse>>> Sessions(Guid companyId, [FromQuery] Guid? registerId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var query = _db.PosSessions.AsNoTracking().Where(s => s.CompanyId == companyId);
        if (registerId is { } r) query = query.Where(s => s.RegisterId == r);
        var total = await query.CountAsync();
        var sessions = await query.OrderByDescending(s => s.OpenedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var codes = await _db.PosRegisters.AsNoTracking().Where(x => x.CompanyId == companyId).ToDictionaryAsync(x => x.Id, x => x.Code);
        var rows = new List<SessionSummaryResponse>();
        foreach (var s in sessions) rows.Add(await SessionSummaryAsync(s, codes.GetValueOrDefault(s.RegisterId) ?? "?"));
        return Ok(new PaginatedResponse<SessionSummaryResponse>(rows, total, page, pageSize));
    }

    // X report while open, Z report once closed.
    [HttpGet("sessions/{sessionId:guid}/report", Name = "GetPosSessionReport")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<SessionReportResponse>> SessionReport(Guid companyId, Guid sessionId)
    {
        var session = await _db.PosSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId && s.CompanyId == companyId);
        if (session is null) return NotFound();
        var register = await _db.PosRegisters.AsNoTracking().FirstAsync(r => r.Id == session.RegisterId);
        return Ok(await _pos.ReportAsync(session, register));
    }

    [HttpPost("sessions/{sessionId:guid}/cash-movements", Name = "AddPosCashMovement")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    [ProducesResponseType(typeof(CashMovementResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<CashMovementResponse>> AddCashMovement(Guid companyId, Guid sessionId, CashMovementRequest request)
    {
        if (await TillPinMissingAsync(companyId) is { } noPin) return noPin;
        // Serialized with closing (same lock), so a movement can't land on a session being posted.
        await using var transaction = _db.Database.SupportsRowLocking() ? await _db.Database.BeginTransactionAsync() : null;
        if (transaction is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM companies WHERE \"Id\" = {companyId} FOR UPDATE");
        }
        var session = await _db.PosSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.CompanyId == companyId);
        if (session is null) return NotFound();
        try
        {
            var m = await _pos.AddCashMovementAsync(companyId, session, request, CurrentUserId);
            await _db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return StatusCode(StatusCodes.Status201Created, new CashMovementResponse(m.Id, m.Kind, m.Amount, m.Reason, m.CounterpartAccountId, m.CreatedAt));
        }
        catch (PosException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // Counts the drawer, records the differences, prints the Z report and posts the session's entry.
    [HttpPost("sessions/{sessionId:guid}/close", Name = "ClosePosSession")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    public async Task<ActionResult<SessionReportResponse>> CloseSession(Guid companyId, Guid sessionId, CloseSessionRequest request)
    {
        if (await TillPinMissingAsync(companyId) is { } noPin) return noPin;
        await using var transaction = _db.Database.SupportsRowLocking() ? await _db.Database.BeginTransactionAsync() : null;
        if (transaction is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM companies WHERE \"Id\" = {companyId} FOR UPDATE");
        }
        var session = await _db.PosSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.CompanyId == companyId);
        if (session is null) return NotFound();
        var register = await _db.PosRegisters.AsNoTracking().FirstAsync(r => r.Id == session.RegisterId);
        var company = await _db.Companies.FirstAsync(c => c.Id == companyId);
        try
        {
            await _pos.CloseSessionAsync(company, session, register, request, CurrentUserId);
            await _db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return Ok(await _pos.ReportAsync(session, register));
        }
        catch (Exception ex) when (ex is PosException or Domain.Ledger.AccountingLockDateViolationException or Domain.Ledger.HardLockDateViolationException
            or Domain.Ledger.TaxLockDateViolationException or Domain.Ledger.UnbalancedJournalEntryException or StockException)
        {
            return BadRequest(ex.Message);
        }
    }

    // docs/POS_TILL_ACCESS.md: once the company has staff PINs, till work needs a PIN-signed-in operator.
    private async Task<ActionResult?> TillPinMissingAsync(Guid companyId, string? fallbackToken = null) =>
        await _operators.PinRequiredAsync(Request, companyId, fallbackToken)
            ? StatusCode(StatusCodes.Status403Forbidden, _localizer["PosPinRequired"].Value)
            : null;

    private async Task<SessionSummaryResponse> SessionSummaryAsync(PosSession s, string registerCode)
    {
        var sales = await _db.PosOrders.AsNoTracking().Where(o => o.SessionId == s.Id)
            .SumAsync(o => o.Kind == PosOrderKind.Sale ? o.Total : -o.Total);
        return new SessionSummaryResponse(s.Id, s.RegisterId, registerCode, s.Number, s.State, s.BusinessDate, s.OpenedAt, s.ClosedAt, sales, s.JournalEntryId);
    }

    // ---- Orders ----

    // Records a till order with its coupon. Sales need Pos: Write; returns and cancellations Approve.
    [HttpPost("orders", Name = "SubmitPosOrder")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    [ProducesResponseType(typeof(PosOrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PosOrderResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<PosOrderResponse>> SubmitOrder(Guid companyId, PosOrderRequest request)
    {
        if (await TillPinMissingAsync(companyId, request.OperatorToken) is { } noPin) return noPin;
        // Returns and cancellations need a manager: the signed-in operator's rights, not the device's.
        if (request.Kind != PosOrderKind.Sale && !await _operators.MayApproveAsync(Request, companyId, _access, request.OperatorToken)) return Forbid();
        await using var transaction = _db.Database.SupportsRowLocking() ? await _db.Database.BeginTransactionAsync() : null;
        if (transaction is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM companies WHERE \"Id\" = {companyId} FOR UPDATE");
        }
        var session = await _db.PosSessions.FirstOrDefaultAsync(s => s.Id == request.SessionId && s.CompanyId == companyId);
        if (session is null) return BadRequest(_localizer["PosSessionNotOpen"].Value);
        var register = await _db.PosRegisters.AsNoTracking().FirstAsync(r => r.Id == session.RegisterId);
        var store = await _db.PosStores.AsNoTracking().FirstAsync(s => s.Id == register.StoreId);
        var company = await _db.Companies.FirstAsync(c => c.Id == companyId);
        try
        {
            // P3: on a shared till the order is the signed-in waiter's (PIN), not the terminal's.
            var operatorId = await _operators.OperatorAsync(Request, companyId, request.OperatorToken) ?? CurrentUserId;
            var operatorName = operatorId == CurrentUserId ? await OperatorNameAsync(companyId) : await _operators.NameAsync(companyId, operatorId);
            // ATK Neni 7.2.5: the operator's personal number for the fiscal coupon.
            var operatorCode = await _db.Employees.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.UserId == operatorId)
                .Select(e => e.PersonalNumber)
                .FirstOrDefaultAsync();
            var result = await _pos.SubmitOrderAsync(company, register, store, session, request, operatorId, operatorName, operatorCode);
            try
            {
                await _db.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();
            }
            catch (Exception ex) when (!result.Duplicate && result.Fiscal.AtkStatus == AtkStatus.SefManaged)
            {
                _logger.LogError("SefCouponUncommitted: the SEF issued coupon {CouponId} with idempotency key {IdempotencyKey} but the order was not committed",
                    result.Fiscal.CouponId, PosService.SefIdempotencyKey(register.Id, result.Order.ClientUuid, PosService.SefKind(result.Fiscal.Type)));
                if (ex is not DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_fiscal_documents_CompanyId_CouponId" } }) throw;
                _db.ChangeTracker.Clear();
                _logger.LogError("SefCouponIdCollision: the SEF issued coupon {CouponId} for register {RegisterId} of company {CompanyId}, a number PAKO already holds",
                    result.Fiscal.CouponId, register.Id, companyId);
                return Conflict(_localizer["PosSefCouponIdCollision"].Value);
            }

            // T02: send to ATK AFTER the DB commit (Doc 4, Art. 25 §5.1: write-once, read-many).
            if (!result.Duplicate && result.Fiscal.AtkStatus == AtkStatus.Pending && await _pos.TryBeginSendAsync(result.Fiscal.Id))
            {
                try
                {
                    await _pos.TrySendToAtkAsync(result.Fiscal);
                    await _db.SaveChangesAsync();
                }
                finally
                {
                    await _pos.EndSendAsync(result.Fiscal.Id);
                }
            }

            var response = await _pos.ToResponseAsync(result.Order, result.Fiscal);
            return result.Duplicate ? Ok(response) : StatusCode(StatusCodes.Status201Created, response);
        }
        catch (PosException ex) when (ex is PosFiscalKeyUnavailableException or PosSefUnavailableException)
        {
            _db.ChangeTracker.Clear();
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (PosSefRefusedException ex)
        {
            _db.ChangeTracker.Clear();
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (Exception ex) when (ex is PosSefCouponMismatchException or PosSefFloorStaleException or PosSefConflictException)
        {
            _db.ChangeTracker.Clear();
            return Conflict(ex.Message);
        }
        catch (Exception ex) when (ex is PosException or StockException or FiscalCouponException or Domain.Ledger.AccountingLockDateViolationException
            or Domain.Ledger.TaxLockDateViolationException or Domain.Ledger.HardLockDateViolationException or Domain.Ledger.UnbalancedJournalEntryException)
        {
            // Nothing of a refused order may linger in the context.
            _db.ChangeTracker.Clear();
            return BadRequest(ex.Message);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_fiscal_documents_CompanyId_CouponId" })
        {
            _db.ChangeTracker.Clear();
            // A coupon id the till reused: a clear refusal, not a 500 its queue would retry forever.
            return BadRequest(_localizer["PosCouponIdTaken"].Value);
        }
    }

    // ---- P3: staff ----

    // Sets the signed-in member's own till PIN.
    [HttpPut("pins/me", Name = "SetMyPosPin")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    public async Task<IActionResult> SetPin(Guid companyId, SetPosPinRequest request)
    {
        try
        {
            await _operators.SetPinAsync(companyId, CurrentUserId, request.Pin);
            await _db.SaveChangesAsync();
            return NoContent();
        }
        catch (PosException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // User request 2026-11-24: an administrator sees who has a till PIN and gives one — typed, or
    // generated at random — so waiters don't each have to log in to set their own. Any employee
    // can get one, with or without a login.
    [HttpGet("pins", Name = "ListPosStaffPins")]
    [RequireCompanyAccess(module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<List<PosStaffPinResponse>>> StaffPins(Guid companyId)
    {
        // Every employee who hasn't left (login or not), then members with a login who aren't employees.
        var today = DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow));
        var employees = await _db.Employees.AsNoTracking()
            .Where(e => e.CompanyId == companyId && (e.TerminationDate == null || e.TerminationDate >= today)).ToListAsync();
        var members = await _db.Memberships.AsNoTracking()
            .Where(m => m.CompanyId == companyId && m.IsActive && m.Role != MembershipRole.ClientCustomer)
            .Where(m => !_db.CompanyRoles.Any(r => r.Id == m.CompanyRoleId && r.BuiltInKey == PosDeviceService.RoleKey))
            .Select(m => m.UserId).Distinct().ToListAsync();
        var userIds = members.Concat(employees.Where(e => e.UserId != null).Select(e => e.UserId!.Value)).Distinct().ToList();
        var emails = await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email);
        var withPin = (await _db.PosPins.AsNoTracking().Where(p => p.CompanyId == companyId).Select(p => p.UserId).ToListAsync()).ToHashSet();

        var rows = employees.Select(e => new PosStaffPinResponse(PosOperatorService.OperatorIdOf(e), e.Name,
            e.UserId is { } u ? emails.GetValueOrDefault(u) : null, e.UserId != null, withPin.Contains(PosOperatorService.OperatorIdOf(e)))).ToList();
        var employeeUsers = employees.Where(e => e.UserId != null).Select(e => e.UserId!.Value).ToHashSet();
        foreach (var userId in members.Where(m => !employeeUsers.Contains(m)))
        {
            var email = emails.GetValueOrDefault(userId);
            rows.Add(new PosStaffPinResponse(userId, await _operators.NameAsync(companyId, userId, email), email, true, withPin.Contains(userId)));
        }
        return Ok(rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }

    [HttpPut("pins/{operatorId:guid}", Name = "SetPosStaffPin")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos, approve: true)]
    public async Task<ActionResult<PosPinIssuedResponse>> SetStaffPin(Guid companyId, Guid operatorId, SetStaffPosPinRequest request)
    {
        try
        {
            var pin = await _operators.IssuePinAsync(companyId, operatorId, request.Pin);
            await _db.SaveChangesAsync();
            return Ok(new PosPinIssuedResponse(operatorId, await _operators.NameAsync(companyId, operatorId), pin));
        }
        catch (PosException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // A waiter signs in on a shared till with their PIN.
    [HttpPost("pins/sign-in", Name = "PosPinSignIn")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Pako.Api.Auth.AuthRateLimit.Policy)]
    public async Task<ActionResult<PosOperatorResponse>> PinSignIn(Guid companyId, PosPinSignInRequest request)
    {
        (Guid UserId, string Token, DateTime ExpiresAt)? found;
        try
        {
            found = await _operators.SignInAsync(companyId, request.Pin, HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "");
        }
        catch (PosException ex)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, ex.Message);
        }
        if (found is null) return BadRequest(_localizer["PosPinWrong"].Value);
        return Ok(new PosOperatorResponse(found.Value.UserId, await _operators.NameAsync(companyId, found.Value.UserId), found.Value.Token, found.Value.ExpiresAt));
    }

    [HttpGet("sessions/{sessionId:guid}/waiters", Name = "ListPosSessionWaiters")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<List<WaiterSummaryResponse>>> Waiters(Guid companyId, Guid sessionId)
    {
        var session = await _db.PosSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId && s.CompanyId == companyId);
        return session is null ? NotFound() : Ok(await _pos.WaitersAsync(session));
    }

    [HttpPost("sessions/{sessionId:guid}/waiter-settlements", Name = "SettlePosWaiter")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Pos)]
    public async Task<ActionResult<List<WaiterSummaryResponse>>> SettleWaiter(Guid companyId, Guid sessionId, SettleWaiterRequest request)
    {
        if (await TillPinMissingAsync(companyId) is { } noPin) return noPin;
        await using var transaction = _db.Database.SupportsRowLocking() ? await _db.Database.BeginTransactionAsync() : null;
        if (transaction is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM companies WHERE \"Id\" = {companyId} FOR UPDATE");
        }
        var session = await _db.PosSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.CompanyId == companyId);
        if (session is null) return NotFound();
        try
        {
            await _pos.SettleWaiterAsync(session, request, CurrentUserId);
            await _db.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return Ok(await _pos.WaitersAsync(session));
        }
        catch (PosException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // Client request 2026-11-24: the total under the POS order list, for every order the filters
    // select; returns and cancellations count negative (as in the POS sales report).
    [HttpGet("orders/totals", Name = "PosOrderListTotals")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<ListSumResponse>> OrderTotals(Guid companyId, [FromQuery] Guid? sessionId = null,
        [FromQuery] string? search = null, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] Guid? registerId = null, [FromQuery] PosOrderKind? kind = null, [FromQuery] PosOrderState? state = null)
    {
        if (!DateRules.IsValid(from) || !DateRules.IsValid(to)) return BadRequest(_localizer["DateNotValid"].Value);
        var query = FilteredOrders(companyId, sessionId, search, from, to, registerId, kind, state);
        var count = await query.CountAsync();
        var total = await query.SumAsync(o => (decimal?)(o.Kind == PosOrderKind.Sale ? o.Total : -o.Total)) ?? 0m;
        return Ok(new ListSumResponse(count, total));
    }

    // Dates are Kosovo calendar days (orders are stamped in UTC).
    private IQueryable<PosOrder> FilteredOrders(Guid companyId, Guid? sessionId, string? search, DateOnly? from, DateOnly? to,
        Guid? registerId, PosOrderKind? kind, PosOrderState? state)
    {
        var query = _db.PosOrders.AsNoTracking().Where(o => o.CompanyId == companyId);
        if (sessionId is { } s) query = query.Where(o => o.SessionId == s);
        if (registerId is { } r) query = query.Where(o => o.RegisterId == r);
        if (kind is { } k) query = query.Where(o => o.Kind == k);
        if (state is { } st) query = query.Where(o => o.State == st);
        if (from is { } fromDate)
        {
            var start = PosService.UtcFromLocal(fromDate.ToDateTime(TimeOnly.MinValue));
            query = query.Where(o => o.OrderedAt >= start);
        }
        if (to is { } toDate)
        {
            var end = PosService.UtcFromLocal(toDate.AddDays(1).ToDateTime(TimeOnly.MinValue));
            query = query.Where(o => o.OrderedAt < end);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = long.TryParse(term, out var coupon)
                ? query.Where(o => _db.FiscalDocuments.Any(d => d.OrderId == o.Id && d.CouponId == coupon) || EF.Functions.ILike(o.Number, LikePattern.Contains(term), LikePattern.EscapeChar))
                : query.Where(o => EF.Functions.ILike(o.Number, LikePattern.Contains(term), LikePattern.EscapeChar));
        }
        return query;
    }

    [HttpGet("orders", Name = "ListPosOrders")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PaginatedResponse<PosOrderSummaryResponse>>> Orders(Guid companyId, [FromQuery] Guid? sessionId = null,
        [FromQuery] string? search = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null, [FromQuery] Guid? registerId = null,
        [FromQuery] PosOrderKind? kind = null, [FromQuery] PosOrderState? state = null)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);
        if (!DateRules.IsValid(from) || !DateRules.IsValid(to)) return BadRequest(_localizer["DateNotValid"].Value);
        var query = FilteredOrders(companyId, sessionId, search, from, to, registerId, kind, state);
        var total = await query.CountAsync();
        var orders = await query.OrderByDescending(o => o.OrderedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var docs = await _db.FiscalDocuments.AsNoTracking().Where(d => ids.Contains(d.OrderId)).ToDictionaryAsync(d => d.OrderId);
        var codes = await _db.PosRegisters.AsNoTracking().Where(x => x.CompanyId == companyId).ToDictionaryAsync(x => x.Id, x => x.Code);
        return Ok(new PaginatedResponse<PosOrderSummaryResponse>(orders.Select(o => new PosOrderSummaryResponse(o.Id, o.Number, o.Kind, o.State, o.OrderedAt,
            codes.GetValueOrDefault(o.RegisterId) ?? "?", o.OperatorName, o.Total, docs.GetValueOrDefault(o.Id)?.CouponId, docs.GetValueOrDefault(o.Id)?.AtkStatus)).ToList(),
            total, page, pageSize));
    }

    [HttpGet("orders/{orderId:guid}", Name = "GetPosOrder")]
    [RequireCompanyAccess(module: AccessModule.Pos)]
    public async Task<ActionResult<PosOrderResponse>> Order(Guid companyId, Guid orderId)
    {
        var order = await _db.PosOrders.AsNoTracking().Include(o => o.Lines).Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.CompanyId == companyId);
        if (order is null) return NotFound();
        var fiscal = await _db.FiscalDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.OrderId == orderId);
        return Ok(await _pos.ToResponseAsync(order, fiscal));
    }

    // The operator on the coupon (AI 01/2026 Art. 7): the linked employee's name, else the login.
    private async Task<string> OperatorNameAsync(Guid companyId)
    {
        var userId = CurrentUserId;
        var name = await _db.Employees.AsNoTracking().Where(e => e.CompanyId == companyId && e.UserId == userId).Select(e => e.Name).FirstOrDefaultAsync();
        if (!string.IsNullOrWhiteSpace(name)) return name;
        var email = User.FindFirstValue(JwtRegisteredClaimNames.Email) ?? User.FindFirstValue(ClaimTypes.Email);
        return string.IsNullOrWhiteSpace(email) ? userId.ToString()[..8] : email.Split('@')[0];
    }
}
