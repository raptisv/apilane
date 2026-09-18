using Apilane.Api.Core.Abstractions;
using Apilane.Api.Core.Configuration;
using Apilane.Api.Core.Enums;
using Apilane.Api.Core.Exceptions;
using Apilane.Api.Core.Extensions;
using Apilane.Api.Core.Grains;
using Apilane.Api.Core.Models.AppModules.Authentication;
using Apilane.Common;
using Apilane.Common.Enums;
using Apilane.Common.Extensions;
using Apilane.Common.Helpers;
using Apilane.Common.Models;
using Apilane.Common.Models.AppModules.Authentication;
using Apilane.Common.Models.Dto;
using Apilane.Common.Security;
using Apilane.Common.Utilities;
using Apilane.Data.Abstractions;
using Microsoft.Extensions.Logging;
using Orleans;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Apilane.Api.Core
{
    public class AccountAPI : IAccountAPI
    {
        private readonly ILogger<AccountAPI> _logger;
        private readonly IApplicationHelperService _applicationHelperService;
        private readonly IApplicationDataService _appDataService;
        private readonly IApplicationDataStoreFactory _dataStore;
        private readonly IApplicationEmailService _appEmailService;
        private readonly IClusterClient _clusterClient; 
        private readonly ApiConfiguration _apiConfiguration;

        public AccountAPI(
            ILogger<AccountAPI> logger,
            IApplicationDataService appDataService,
            IApplicationDataStoreFactory dataStore,
            IApplicationEmailService appEmailService,
            ApiConfiguration currentConfiguration,
            IApplicationHelperService applicationHelperService,
            IClusterClient clusterClient)
        {
            _appDataService = appDataService;
            _logger = logger;
            _dataStore = dataStore;
            _appEmailService = appEmailService;
            _apiConfiguration = currentConfiguration;
            _applicationHelperService = applicationHelperService;
            _clusterClient = clusterClient;
        }

        public async Task<LoginResponseDto> LoginAsync(
            DBWS_Application application,
            DBWS_Entity usersEntity,
            string? username,
            string? email,
            string password)
        {
            var properties = usersEntity.Properties.Where(x => !x.IsPrimaryKey).ToList();

            if (string.IsNullOrWhiteSpace(password))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, nameof(password));
            }

            Dictionary<string, object?>? drUser = null;
            string loginName;

            if (!string.IsNullOrWhiteSpace(email))
            {
                if (!Utils.IsValidEmail(email))
                {
                    throw new ApilaneException(AppErrors.VALIDATION, "Email is not valid", nameof(email));
                }

                loginName = GetLoginRateLimitName(email);
                await EnforceLoginRateLimitAsync(application.Token, loginName);

                drUser = await GetUserByPropertyAsync(nameof(Users.Email), email);
            }
            else if (!string.IsNullOrWhiteSpace(username))
            {
                loginName = GetLoginRateLimitName(username);
                await EnforceLoginRateLimitAsync(application.Token, loginName);

                drUser = await GetUserByPropertyAsync(nameof(Users.Username), username);
            }
            else // If both email and user name are missing
            {
                throw new ApilaneException(AppErrors.REQUIRED, "User name or email is required to login", nameof(email));
            }

            // Verify the password in code, never in SQL: stored values are one-way hashes, or the
            // legacy reversible format for users that have not logged in since the upgrade.
            if (drUser is null ||
                !PasswordHasher.VerifyAny(password, Utils.GetString(drUser[nameof(Users.Password)]), application.EncryptionKey, out var needsRehash))
            {
                throw new ApilaneException(AppErrors.ERROR, "Invalid login attempt");
            }

            // The limit is on the attempts since the last success: a user who signs in often is never held up by it
            ApplicationRateLimiter.GetOrCreate(application.Token).Reset(loginName, LoginRateLimitEndpoint, LoginRateLimitAction);

            if (needsRehash)
            {
                // Transparently migrate the legacy value to a one-way hash on first successful login.
                await _dataStore.UpdateDataAsync(
                    nameof(Users),
                    new Dictionary<string, object?>()
                    {
                        { nameof(Users.Password), PasswordHasher.Hash(password) }
                    },
                    new FilterData(nameof(Users.ID), FilterData.FilterOperators.equal, Utils.GetLong(drUser[nameof(Users.ID)]), PropertyType.Number));
            }

            drUser = ClearUserData(application, drUser)
                ?? throw new ApilaneException(AppErrors.ERROR, "Invalid login attempt");

            if (!application.AllowLoginUnconfirmedEmail)
            {
                bool emailConfirmed = Utils.GetBool(drUser[nameof(Users.EmailConfirmed)]);
                if (!emailConfirmed)
                {
                    throw new ApilaneException(AppErrors.UNCONFIRMED_EMAIL);
                }
            }

            var userId = Utils.GetLong(drUser[nameof(Users.ID)]);

            // Clean up any expired auth tokens
            await DeleteExpiredAuthTokensAsync(application, userId);

            // Create and store a new AuthToken
            var authToken = Guid.NewGuid().ToString();

            var authTokenId = await _dataStore.CreateDataAsync(
                nameof(AuthTokens),
                new Dictionary<string, object?>()
                {
                    { nameof(AuthTokens.Owner), userId },
                    { nameof(AuthTokens.Created), Utils.GetUnixTimestampMilliseconds(DateTime.UtcNow) },
                    { nameof(AuthTokens.Token), authToken }
                }, false)
                ?? throw new ApilaneException(AppErrors.ERROR, "Failed to create authentication token");

            // Clear any cached secret for this token id used by signed-request auth.
            // (Ids are never reused in production, but a full data reset can recreate them.)
            await _clusterClient.GetAuthTokenByIdGrain(application.Token, authTokenId).ResetAsync();

            // Update last login
            await _dataStore.UpdateDataAsync(
                nameof(Users),
                new Dictionary<string, object?>()
                {
                    { nameof(Users.LastLogin), Utils.GetUnixTimestampMilliseconds(DateTime.UtcNow) }
                },
                new FilterData(nameof(Users.ID), FilterData.FilterOperators.equal, userId, PropertyType.Number));

            return new LoginResponseDto()
            {
                User = drUser,
                AuthToken = authToken,
                AuthTokenID = authTokenId
            };
        }

        // Login attempts per login name, and per application (any name), with the window of each
        private const int LoginAttemptsPerName = 20;
        private static readonly TimeSpan LoginAttemptsPerNameWindow = TimeSpan.FromMinutes(5);
        private const int LoginAttemptsPerApplication = 600;
        private static readonly TimeSpan LoginAttemptsPerApplicationWindow = TimeSpan.FromMinutes(1);
        private const string LoginRateLimitEndpoint = "account:login";
        private const string LoginRateLimitAction = "post";

        /// <summary>
        /// Login is limited per login name, so that passwords cannot be guessed against one account as fast as the
        /// server answers, and per application. The application budget is taken first, as the e-mail endpoints do:
        /// rotating names cannot get around it, and it bounds how many names the limiter keeps. Both are taken before
        /// the user is looked up, so an unknown name is limited like a known one and a right password does not help.
        /// </summary>
        private static async Task EnforceLoginRateLimitAsync(string appToken, string loginName)
        {
            var limiter = ApplicationRateLimiter.GetOrCreate(appToken);

            if (!await limiter.TryAcquireAsync(LoginAttemptsPerApplication, LoginAttemptsPerApplicationWindow, null, "account:login:application", LoginRateLimitAction, default)
                || !await limiter.TryAcquireAsync(LoginAttemptsPerName, LoginAttemptsPerNameWindow, loginName, LoginRateLimitEndpoint, LoginRateLimitAction, default))
            {
                throw new ApilaneException(AppErrors.RATE_LIMIT_EXCEEDED);
            }
        }

        /// <summary>
        /// The name a login is counted under: lower-cased, as login matches it without regard to case. The limiter
        /// keeps it in memory, so at most <see cref="Globals.MaxEmailLength"/> characters of it (longer names share
        /// the count of their first characters).
        /// </summary>
        private static string GetLoginRateLimitName(string loginName)
        {
            var name = loginName.Trim().ToLowerInvariant();

            return name.Length > Globals.MaxEmailLength
                ? name[..Globals.MaxEmailLength]
                : name;
        }

        private async Task DeleteExpiredAuthTokensAsync(
            DBWS_Application application,
            long userId)
        {
            FilterData expiredAuthTokensFilter;
            if (application.ForceSingleLogin)
            {
                // Delete all other tokens if required (force logout other logins)
                expiredAuthTokensFilter = new(nameof(AuthTokens.Owner), FilterData.FilterOperators.equal, userId, PropertyType.Number);
            }
            else
            {
                // Clean up any expired tokens
                var expiredTokensMinDate = Utils.GetUnixTimestampMilliseconds(DateTime.UtcNow.AddMinutes(-Math.Abs(application.AuthTokenExpireMinutes)));
                expiredAuthTokensFilter = new FilterData(FilterData.FilterLogic.AND, new List<FilterData>()
                {
                    new(nameof(AuthTokens.Owner), FilterData.FilterOperators.equal, userId, PropertyType.Number),
                    new(nameof(AuthTokens.Created), FilterData.FilterOperators.less, expiredTokensMinDate, PropertyType.Date)
                });
            }

            await RevokeAuthTokensAsync(application.Token, expiredAuthTokensFilter);
        }

        public async Task<LoginResponseDto> RenewAuthTokenAsync(string appToken, Users currentUser)
        {
            // Renew answers like login: the user, the new token and its id (needed to sign requests)
            var drUser = await _appDataService.GetUserByIdAsync(appToken, currentUser.ID)
                ?? throw new ApilaneException(AppErrors.UNAUTHORIZED);

            var newAuthToken = Guid.NewGuid().ToString();

            // Create the new token
            var newAuthTokenId = await _dataStore.CreateDataAsync(
                nameof(AuthTokens),
                new Dictionary<string, object?>()
                {
                    { nameof(AuthTokens.Owner), currentUser.ID },
                    { nameof(AuthTokens.Token), newAuthToken },
                    { nameof(AuthTokens.Created), Utils.GetUnixTimestampMilliseconds(DateTime.UtcNow) }
                }, false)
                ?? throw new ApilaneException(AppErrors.ERROR, "Failed to create authentication token");

            // Clear any cached secret for this token id used by signed-request auth.
            await _clusterClient.GetAuthTokenByIdGrain(appToken, newAuthTokenId).ResetAsync();

            return new LoginResponseDto()
            {
                User = drUser,
                AuthToken = newAuthToken,
                AuthTokenID = newAuthTokenId
            };
        }

        public async Task<UserDataDto> GetUserDataAsync(
            string appToken,
            Users currentUser,
            List<DBWS_Security> appSecurityList)
        {
            var drUser = await _appDataService.GetUserByIdAsync(appToken, currentUser.ID)
                ?? throw new ApilaneException(AppErrors.UNAUTHORIZED);

            return new UserDataDto()
            {
                User = drUser.ToDictionary(),
                Security = GetSecurityForUserRoles(Utils.GetString(currentUser.Roles), appSecurityList)
            };
        }

        private List<UserSecurityDto> GetSecurityForUserRoles(
            string roles,
            List<DBWS_Security> appSecurityList)
        {
            var rolesList = roles.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            rolesList.Add(Globals.ANONYMOUS);
            rolesList.Add(Globals.AUTHENTICATED);

            return appSecurityList
                .Where(x => rolesList.Contains(x.RoleID))
                .Select(x => new UserSecurityDto()
                {
                    Role = x.RoleID,
                    Name = x.Name,
                    Type = x.TypeID_Enum.ToString(),
                    Action = x.Action,
                    Properties = Utils.GetString(x.Properties).Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                }).ToList();
        }

        public async Task<long> RegisterAsync(
            string appToken,
            DBWS_Entity usersEntity,
            DatabaseType databaseType,
            string applicationServerUrl,
            EmailSettings? emailSettings,
            string appEncryptionKey,
            string? differentiationEntity,
            JsonObject userJObject,
            bool allowUserRegister)
        {
            if (userJObject == null)
            {
                throw new ApilaneException(AppErrors.EMPTY_BODY);
            }

            if (!allowUserRegister)
            {
                throw new ApilaneException(AppErrors.ERROR, "Register is not allowed");
            }

            var usersProperties = usersEntity.Properties.Where(x => !x.IsPrimaryKey).ToList();

            var propertyValues = new Dictionary<string, object?>();

            foreach (var prop in usersProperties)
            {
                object? value = null;

                if (prop.Name.Equals(nameof(Users.Created)))
                {
                    value = Utils.GetUnixTimestampMilliseconds(DateTime.UtcNow).ToString();
                }
                else if (prop.Name.Equals(nameof(Users.LastLogin)))
                {
                    value = null;
                }
                else if (prop.Name.Equals(nameof(Users.EmailConfirmed)))
                {
                    value = false;
                }
                else if (!string.IsNullOrWhiteSpace(differentiationEntity) && usersEntity.HasDifferentiationProperty && prop.Name.Equals(differentiationEntity.GetDifferentiationPropertyName()))
                {
                    value = null;
                }
                else if (prop.Name.Equals(nameof(Users.Roles)))// IMPORTANT! DO NOT ALLOW SET ROLE ON REGISTER. Only users with put permission will update it.
                {
                    value = null;
                }
                else
                {
                    if (prop.Name.Equals(nameof(Users.Email)))
                    {
                        var newEmail = userJObject.GetObjectProperty(nameof(Users.Email));

                        if (!Utils.IsValidEmail(newEmail))
                        {
                            throw new ApilaneException(AppErrors.VALIDATION, "Email is not valid", "Email");
                        }
                    }

                    value = _appDataService.GetPropertyValue(differentiationEntity, appEncryptionKey, usersEntity, prop, userJObject, null);
                }

                propertyValues[prop.Name] = value;
            }

            // The unique index of the table ignores case only on some databases
            await _appDataService.EnsureUniqueUserNameAndEmailAsync(usersEntity, propertyValues, null);

            var newUserID = await _dataStore.CreateDataAsync(
                usersEntity.Name,
                propertyValues,
                false);

            if (!newUserID.HasValue)
            {
                throw new Exception("Could not register user | New user id cannot be null");
            }

            var drUserThatAcceptsTheEmail = await _appDataService.GetUserByIdAsync(appToken, newUserID.Value);

            if (drUserThatAcceptsTheEmail is not null)
            {
                // The user exists from here on: a confirmation mail that cannot go out (e.g. incomplete SMTP settings)
                // is logged, not answered as a failed registration that a retry would meet as a duplicate Email.
                try
                {
                    await _appEmailService.SendEmailFromApplication_FireAndForgetAsync(
                        appToken,
                        applicationServerUrl,
                        emailSettings,
                        EmailEventsCodes.UserRegisterConfirmation,
                        drUserThatAcceptsTheEmail,
                        drUserThatAcceptsTheEmail);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Register | The confirmation mail of new user {UserId} was not sent: {Reason}", newUserID.Value, ex.Message);
                }
            }

            return newUserID.Value;
        }

        public async Task<Dictionary<string, object?>> UpdateAsync(
            string appToken,
            DBWS_Entity usersEntity,
            Users currentUser,
            DatabaseType databaseType,
            string appEncryptionKey,
            string? differentiationEntity,
            JsonObject userJObject)
        {
            var nonSystemProperties = usersEntity.Properties.Where(x => !x.IsSystem).ToList();

            var propertiesRequestedToUpdate = new List<string>();
            foreach (KeyValuePair<string, JsonNode?> prop in userJObject)
            {
                if (!propertiesRequestedToUpdate.Contains(prop.Key))
                {
                    propertiesRequestedToUpdate.Add(prop.Key);
                }
            }

            // Names are matched the way GetPropertyValue reads the values (without regard to case): a name that
            // selects a property but finds no value would write NULL.
            nonSystemProperties = nonSystemProperties.Where(x => propertiesRequestedToUpdate.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).ToList();

            if (nonSystemProperties.Count == 0)
            {
                throw new ApilaneException(AppErrors.NO_PROPERTIES_PROVIDED, entity: nameof(Users));
            }

            // The values are read (and refused if invalid) before the history snapshot, so a refused body leaves nothing behind
            var columnsAndValuesToUpdate = new Dictionary<string, object?>();
            foreach (var nonSystemProperty in nonSystemProperties)
            {
                columnsAndValuesToUpdate[nonSystemProperty.Name] = _appDataService.GetPropertyValue(differentiationEntity, appEncryptionKey, usersEntity, nonSystemProperty, userJObject, currentUser);
            }

            if (usersEntity.RequireChangeTracking)
            {
                // Get the full user object, in case there are custom properties included
                var userData = await _dataStore.GetDataByIdAsync(nameof(Users), currentUser.ID, null);
                if (userData is not null)
                {
                    await _applicationHelperService.CreateHistoryAsync(usersEntity.Name, currentUser.ID, currentUser.ID, userData);
                }
            }

            await _dataStore.UpdateDataAsync(
                nameof(Users),
                columnsAndValuesToUpdate,
                new FilterData(nameof(Users.ID), FilterData.FilterOperators.equal, currentUser.ID, PropertyType.Number));

            var drUser = await _appDataService.GetUserByIdAsync(appToken, currentUser.ID) ?? throw new Exception("Could not find user");

            return drUser.ToDictionary();
        }

        public async Task<string?> ConfirmAsync(
            string appToken,
            string confirmationToken,
            string appName,
            string? emailConfirmationRedirectUrl)
        {
            var userIdForToken = await _applicationHelperService.GetUserIdFromEmailConfitmationTokenAsync(confirmationToken);

            if (userIdForToken is null)
            {
                // Not the token: it is a one-time secret, and a near miss of a live token is still a lead
                _logger.LogWarning("Email confirmation token not found or expired");
                return null;
            }

            await ConfirmUserEmailAsync(appToken, userIdForToken.Value);

            // Do not delete the token, it might be requested again.

            var redirectToUrl = string.IsNullOrWhiteSpace(emailConfirmationRedirectUrl) ?
                $"{_apiConfiguration.PortalUrl.Trim('/')}/account/email-confirmed"
                : emailConfirmationRedirectUrl;

            return redirectToUrl;
        }

        private async Task ConfirmUserEmailAsync(string appToken, long userId)
        {
            var drUser = await _appDataService.GetUserByIdAsync(appToken, userId);

            // Do not show that we did not find the user

            if (drUser is not null &&
                !Utils.GetBool(drUser[nameof(Users.EmailConfirmed)]))
            {
                // Confirm user
                await _dataStore.UpdateDataAsync(
                    nameof(Users),
                    new Dictionary<string, object?>()
                    {
                        { nameof(Users.EmailConfirmed), true }
                    },
                    new FilterData(nameof(Users.ID), FilterData.FilterOperators.equal, userId, PropertyType.Number));
            }
        }

        public async Task ConfirmEmailWithTokenAsync(DBWS_Application application, string? confirmationToken)
        {
            await EnforceTokenRateLimitAsync(application.Token, "email:confirm:token");

            if (string.IsNullOrWhiteSpace(confirmationToken))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, "Token");
            }

            var userId = await _applicationHelperService.GetUserIdFromEmailConfitmationTokenAsync(confirmationToken);

            if (userId is null)
            {
                // Not the token: it is a one-time secret, and a near miss of a live token is still a lead
                _logger.LogWarning("Email confirmation token not found or expired");
                throw new ApilaneException(AppErrors.VALIDATION, "Invalid or expired token.", "Token");
            }

            // Do not delete the token, it might be requested again.
            await ConfirmUserEmailAsync(application.Token, userId.Value);
        }

        public async Task ResetPasswordWithTokenAsync(DBWS_Application application, string? resetToken, string? newPassword)
        {
            await EnforceTokenRateLimitAsync(application.Token, "email:reset:token");

            // The checks of the ready-made reset page, in its words
            if (string.IsNullOrWhiteSpace(newPassword))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, "Password");
            }

            if (newPassword.Length < Globals.MinResetPasswordLength)
            {
                throw new ApilaneException(AppErrors.VALIDATION, $"The Password must be at least {Globals.MinResetPasswordLength} characters long.", "Password");
            }

            if (newPassword.Length > Globals.MaxResetPasswordLength)
            {
                throw new ApilaneException(AppErrors.VALIDATION, $"The Password must be at most {Globals.MaxResetPasswordLength} characters long.", "Password");
            }

            if (string.IsNullOrWhiteSpace(resetToken))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, "Token");
            }

            var userId = await _applicationHelperService.GetUserIdFromPasswordResetTokenAsync(resetToken);

            // ResetPasswordAsync also ends every session of the user and invalidates all their reset links
            if (userId is null || !await ResetPasswordAsync(application, userId.Value, newPassword))
            {
                // Not the token: it is a one-time secret
                _logger.LogWarning("Password reset token not found or expired");
                throw new ApilaneException(AppErrors.VALIDATION, "Invalid or expired token.", "Token");
            }
        }

        /// <summary>
        /// The calls that spend a token share the limits of the other e-mail endpoints: an allowance for the whole
        /// application, taken before the token is looked up.
        /// </summary>
        private static async Task EnforceTokenRateLimitAsync(string appToken, string endpoint)
        {
            if (!await ApplicationRateLimiter.GetOrCreate(appToken).TryAcquireAsync(60, TimeSpan.FromMinutes(1), null, endpoint, "post", default))
            {
                throw new ApilaneException(AppErrors.RATE_LIMIT_EXCEEDED);
            }
        }

        public async Task<bool> ChangePasswordAsync(
            DBWS_Application application,
            Users currentUser,
            string currentPassword,
            string newPassword)
        {
            if (string.IsNullOrWhiteSpace(currentPassword))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, nameof(currentPassword));
            }

            // The authenticated user is deliberately sanitized and cached. Read the current stored
            // credential, or a previous password could still be accepted after it has been changed.
            // It is a one-way hash, or the legacy value for users that have not logged in since the upgrade.
            var user = await _dataStore.GetDataByIdAsync(
                nameof(Users), currentUser.ID, new List<string> { nameof(Users.Password) });
            var storedPassword = user is not null && user.TryGetValue(nameof(Users.Password), out var value)
                ? Utils.GetString(value)
                : null;

            if (!PasswordHasher.VerifyAny(currentPassword, storedPassword, application.EncryptionKey, out _))
            {
                throw new ApilaneException(AppErrors.VALIDATION, "Invalid password", nameof(currentPassword));
            }

            if (string.IsNullOrWhiteSpace(newPassword))
            {
                throw new ApilaneException(AppErrors.REQUIRED, null, nameof(newPassword));
            }

            if (newPassword.Length < 8)
            {
                throw new ApilaneException(AppErrors.VALIDATION, "Minimum 8 characters", nameof(newPassword));
            }

            if (newPassword.Length > 20)
            {
                throw new ApilaneException(AppErrors.VALIDATION, "Maximum 20 characters", nameof(newPassword));
            }

            return await ResetPasswordAsync(application, currentUser.ID, newPassword);
        }

        public async Task<bool> ResetPasswordAsync(DBWS_Application application, long userId, string newPassword)
        {
            var rowsAffected = await _dataStore.UpdateDataAsync(
                nameof(Users),
                new Dictionary<string, object?>()
                {
                    { nameof(Users.Password), PasswordHasher.Hash(newPassword) }
                },
                new FilterData(nameof(Users.ID), FilterData.FilterOperators.equal, userId, PropertyType.Number));

            if (rowsAffected != 1)
            {
                return false;
            }

            // Recovery must invalidate every outstanding link, not only the one just submitted.
            await _applicationHelperService.DeletePasswordResetTokensForUserAsync(userId);
            await LogoutEverywhereAsync(application, userId);
            return true;
        }

        public async Task<long> LogoutEverywhereAsync(DBWS_Application application, long userId)
        {
            return await RevokeAuthTokensAsync(application.Token,
                new FilterData(nameof(AuthTokens.Owner), FilterData.FilterOperators.equal, userId, PropertyType.Number));
        }

        public async Task<long> LogoutEverywhereAsync(string appToken, IReadOnlyCollection<long> userIds)
        {
            if (userIds.Count == 0)
            {
                return 0;
            }

            return await RevokeAuthTokensAsync(appToken,
                new FilterData(nameof(AuthTokens.Owner), FilterData.FilterOperators.contains, string.Join(",", userIds), PropertyType.Number));
        }

        private async Task<long> RevokeAuthTokensAsync(string appToken, FilterData filter)
        {
            // Capture all token identities before deleting their rows. A page limit would leave later
            // sessions active; the ids are also needed to discard the signed-request secret caches.
            var tokens = await _dataStore.GetPagedDataAsync(nameof(AuthTokens),
                new List<string> { nameof(AuthTokens.ID), nameof(AuthTokens.Token) }, filter, null, -1, -1);
            if (tokens.Count == 0)
            {
                return 0;
            }

            // Revoke the captured sessions: a concurrent new login is not part of this snapshot.
            // Never delete a newly issued token whose already-warmed grain we did not capture.
            var capturedTokensFilter = new FilterData(FilterData.FilterLogic.AND, new List<FilterData>
            {
                filter,
                new FilterData(nameof(AuthTokens.ID), FilterData.FilterOperators.contains,
                    string.Join(",", tokens.Select(x => Utils.GetLong(x[nameof(AuthTokens.ID)]))), PropertyType.Number)
            });
            var count = await _dataStore.DeleteDataAsync(nameof(AuthTokens), capturedTokensFilter);

            await ResetSessionCachesAsync(appToken, tokens);

            return count;
        }

        public async Task<List<long>> DeleteUsersAndEndSessionsAsync(
            string appToken,
            IReadOnlyCollection<long> userIds,
            Func<Task<List<long>>> deleteUsersAsync)
        {
            if (userIds.Count == 0)
            {
                return await deleteUsersAsync();
            }

            // Read before the delete, which takes the token rows with it (the foreign key cascades): the cached
            // sessions could not be found afterwards. Nothing is revoked yet, so a delete that fails changes nothing.
            var tokens = await _dataStore.GetPagedDataAsync(nameof(AuthTokens),
                new List<string> { nameof(AuthTokens.ID), nameof(AuthTokens.Token), nameof(AuthTokens.Owner) },
                new FilterData(nameof(AuthTokens.Owner), FilterData.FilterOperators.contains, string.Join(",", userIds), PropertyType.Number),
                null, -1, -1);

            var deletedUserIds = await deleteUsersAsync();

            if (deletedUserIds.Count > 0)
            {
                // Usually gone already with their users; removed here too should the foreign key not cascade
                await _dataStore.DeleteDataAsync(nameof(AuthTokens),
                    new FilterData(nameof(AuthTokens.Owner), FilterData.FilterOperators.contains, string.Join(",", deletedUserIds), PropertyType.Number));

                await ResetSessionCachesAsync(appToken, tokens.Where(x => deletedUserIds.Contains(Utils.GetLong(x[nameof(AuthTokens.Owner)]))));
            }

            return deletedUserIds;
        }

        // The tokens are gone from the database: their cached user and signing secret must go too, or a cache that is
        // already warm keeps authenticating until it next checks the database
        private async Task ResetSessionCachesAsync(string appToken, IEnumerable<Dictionary<string, object?>> tokens)
        {
            foreach (var token in tokens)
            {
                if (Guid.TryParse(Utils.GetString(token[nameof(AuthTokens.Token)]), out var guidToken))
                {
                    await _clusterClient.GetAuthTokenUserGrain(appToken, guidToken).ResetAsync();
                }

                await _clusterClient.GetAuthTokenByIdGrain(appToken, Utils.GetLong(token[nameof(AuthTokens.ID)])).ResetAsync();
            }
        }

        /// <summary>
        /// Loads the raw user row (including the stored password value) matching the given
        /// identifying property. Callers must verify the password with <see cref="PasswordHasher"/>
        /// and then strip it with <see cref="ClearUserData"/> before returning the row.
        /// </summary>
        private async Task<Dictionary<string, object?>?> GetUserByPropertyAsync(
            string propertyName,
            string value)
        {
            var result = await _dataStore.GetPagedDataAsync(
                nameof(Users),
                null,
                new FilterData(propertyName, FilterData.FilterOperators.equal, value, PropertyType.String),
                null, 1, 1);

            return result?.Count == 1 ? result.Single() : null;
        }

        private Dictionary<string, object?>? ClearUserData(
            DBWS_Application application,
            Dictionary<string, object?>? drUser)
        {
            if (drUser != null)
            {
                var entity = application.Entities.Single(x => x.Name.Equals(nameof(Users)));

                // The password is a one-way hash (never decryptable) and is removed below.
                foreach (var property in entity.Properties.Where(x => x.Encrypted && !PasswordHasher.IsUsersPasswordProperty(entity.Name, x.Name)))
                {
                    var propertyValue = drUser[property.Name];
                    if (propertyValue is not null)
                    {
                        string appEncryptionKey = application.EncryptionKey.Decrypt(Globals.EncryptionKey);
                        drUser[property.Name] = Encryptor.Decrypt(propertyValue.ToString(), appEncryptionKey);
                    }
                }

                // IMPORTANT
                drUser[nameof(Users.Password)] = null;
            }

            return drUser;
        }
    }
}
