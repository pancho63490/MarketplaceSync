using MarketplaceSync.Web.ViewModels;

using Microsoft.AspNetCore.Authorization;

using Microsoft.AspNetCore.Identity;

using Microsoft.AspNetCore.Mvc;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;

namespace MarketplaceSync.Web.Controllers
{ [AllowAnonymous]
    public class AccountController : Controller
    {
        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly UserManager<IdentityUser> _userManager;
        private readonly AppDbContext _context;
        private readonly ILogger<AccountController> _logger;

        public AccountController(
            SignInManager<IdentityUser> signInManager,
            UserManager<IdentityUser> userManager,
            AppDbContext context,
            ILogger<AccountController> logger)
        {
            _signInManager = signInManager;
            _userManager = userManager;
            _context = context;
            _logger = logger;
        }

        [HttpGet]
        public async Task<IActionResult> Login(string? returnUrl = null)
        {
            ViewData["RegistrationOpen"] = await RegistrationOpenAsync();
            return View(new LoginViewModel
            {
                ReturnUrl = returnUrl
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var result = await _signInManager.PasswordSignInAsync(
                model.Email,
                model.Password,
                model.RememberMe,
                lockoutOnFailure: true
            );

            if (result.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                    return Redirect(model.ReturnUrl);

                return RedirectToAction("Index", "Home");
            }

            if (result.IsLockedOut)
            {
                _logger.LogWarning("Login locked after repeated failures.");
                ModelState.AddModelError("", "Demasiados intentos fallidos. Espera 15 minutos y vuelve a intentar, o recupera tu contraseña.");
                return View(model);
            }

            ModelState.AddModelError("", "Correo o contraseña incorrectos.");
            return View(model);
        }

        [HttpGet]
        public async Task<IActionResult> Register()
        {
            if (!await RegistrationOpenAsync())
                return RegistrationClosed();
            return View(new RegisterViewModel());
        }

        /// <summary>App privada: solo se crea la primera cuenta, salvo que el servidor abra el registro (Registration__Open=true).</summary>
        private Task<bool> RegistrationOpenAsync() => MarketplaceSync.Services.Auth.RegistrationPolicy.IsOpenAsync(
            _context, HttpContext.RequestServices.GetRequiredService<IConfiguration>());

        private IActionResult RegistrationClosed()
        {
            TempData["Error"] = "Esta app es privada y ya tiene dueño. Inicia sesión con tu cuenta.";
            return RedirectToAction(nameof(Login));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(RegisterViewModel model)
        {
            if (!await RegistrationOpenAsync())
                return RegistrationClosed();
            if (!ModelState.IsValid)
                return View(model);

            var user = new IdentityUser
            {
                UserName = model.Email,
                Email = model.Email
            };

            await using var transaction = await _context.Database.BeginTransactionAsync();
            var result = await _userManager.CreateAsync(user, model.Password);

            if (result.Succeeded)
            {
                try
                {
                    var organization = new Organization
                    {
                        Name = model.OrganizationName.Trim(),
                        Slug = BuildOrganizationSlug(model.OrganizationName)
                    };

                    _context.Organizations.Add(organization);
                    _context.OrganizationMemberships.Add(new OrganizationMembership
                    {
                        Organization = organization,
                        UserId = user.Id,
                        Role = OrganizationRoles.Owner
                    });

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();
                    await _signInManager.SignInAsync(user, isPersistent: false);
                    return RedirectToAction("Index", "Home");
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();
                    _logger.LogError(ex, "No se pudo crear la organización para el usuario {UserId}.", user.Id);
                    ModelState.AddModelError("", "No se pudo crear el negocio. Intenta nuevamente.");
                    return View(model);
                }
            }

            await transaction.RollbackAsync();

            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("", error.Description);
            }

            return View(model);
        }

        private static string BuildOrganizationSlug(string name)
        {
            var normalized = name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
            var builder = new StringBuilder();
            var previousWasSeparator = false;

            foreach (var character in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                    continue;

                if (char.IsLetterOrDigit(character))
                {
                    builder.Append(character);
                    previousWasSeparator = false;
                }
                else if (!previousWasSeparator && builder.Length > 0)
                {
                    builder.Append('-');
                    previousWasSeparator = true;
                }
            }

            var prefix = builder.ToString().Trim('-');
            if (string.IsNullOrWhiteSpace(prefix))
                prefix = "negocio";

            return $"{prefix[..Math.Min(prefix.Length, 150)]}-{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 33, 180)];
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            return RedirectToAction("Login", "Account");
        }

        [HttpGet]
        public IActionResult ForgotPassword() => View();

        [HttpGet]
        public IActionResult ResetPassword(string? userId, string? token)
        {
            KeepLinkPrivate();
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(token))
                return RedirectToAction(nameof(ForgotPassword));
            return View(new ResetPasswordViewModel { UserId = userId, Token = token });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
        {
            KeepLinkPrivate();
            if (!ModelState.IsValid)
                return View(model);

            var result = await MarketplaceSync.Services.Auth.PasswordRecoveryService.ResetAsync(
                _userManager, model.UserId, model.Token, model.Password);
            if (!result.Succeeded)
            {
                foreach (var error in result.Errors)
                    ModelState.AddModelError("", error.Description);
                return View(model);
            }

            await _signInManager.SignOutAsync();
            TempData["Success"] = "Contraseña cambiada. Entra con la nueva y quita PasswordRecovery__Email de las variables del servidor.";
            return RedirectToAction(nameof(Login));
        }

        /// <summary>El enlace trae la llave para cambiar la contraseña: no se guarda en caché ni se manda a otros sitios.</summary>
        private void KeepLinkPrivate()
        {
            Response.Headers.CacheControl = "no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
        }

        [HttpGet]
        public IActionResult AccessDenied()
        {
            return View();
        }
    }
}
