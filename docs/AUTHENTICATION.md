# Authentication Architecture

## Overview

Backer uses JWT (JSON Web Token) authentication across all components. This document describes how authentication works in the Frontend (Poe/Blazor), BackerAgent, and the API (Hannibal).

## Architecture Diagram

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                              API (Hannibal)                                  │
│                                                                             │
│  ┌─────────────────────┐    ┌─────────────────────┐                        │
│  │  /api/authb/v1/token │    │  JWT Validation     │                        │
│  │  (Token Endpoint)    │    │  Middleware         │                        │
│  │                      │    │                     │                        │
│  │  - Validates creds   │    │  - ValidateIssuer   │                        │
│  │  - Returns JWT       │    │  - ValidateAudience │                        │
│  │                      │    │  - ValidateSigningKey│                        │
│  └─────────────────────┘    └─────────────────────┘                        │
│            ↑                          ↑                                     │
└────────────│──────────────────────────│─────────────────────────────────────┘
             │                          │
             │ POST credentials         │ Bearer token
             │                          │
┌────────────│──────────────────────────│─────────────────────────────────────┐
│            │                          │                                     │
│  ┌─────────┴───────────┐    ┌────────┴────────┐                            │
│  │   AutoAuthHandler   │───▶│  HTTP Requests  │                            │
│  │                     │    │  with JWT       │                            │
│  │  - Intercepts 401   │    │                 │                            │
│  │  - Auto-refreshes   │    │  Authorization: │                            │
│  │  - Retries request  │    │  Bearer eyJ...  │                            │
│  └─────────────────────┘    └─────────────────┘                            │
│                                                                             │
│                         BackerAgent                                         │
└─────────────────────────────────────────────────────────────────────────────┘

┌─────────────────────────────────────────────────────────────────────────────┐
│                                                                             │
│  ┌─────────────────────┐    ┌─────────────────────┐                        │
│  │  Cookie Auth        │    │  AddTokenHandler    │                        │
│  │  (ASP.NET Identity) │───▶│                     │                        │
│  │                     │    │  - Extracts token   │                        │
│  │  - Login via UI     │    │  - Adds to requests │                        │
│  │  - Session cookie   │    │                     │                        │
│  └─────────────────────┘    └─────────────────────┘                        │
│                                                                             │
│                      Frontend (Poe/Blazor)                                  │
└─────────────────────────────────────────────────────────────────────────────┘
```

## Components

### 1. API (Hannibal) - Token Issuer & Validator

The API serves as both the **token issuer** and the **resource server**.

#### Token Endpoint

**Endpoint:** `POST /api/authb/v1/token`

**Purpose:** Issues JWT tokens in exchange for valid credentials.

**Location:** `Api/Program.cs`

A login lasts one hour. The caller can ask for another duration with `?lifetimeSeconds=`, and gets 90 days
(`ITokenService.MaxLifetime`) at most. `ExpiresIn` in the answer is what the token really lasts. A wrong
password gets 401 without a `WWW-Authenticate` header; a refused token on any other route gets 401 with
one.

#### Token Creation

**Location:** `Tools/TokenService.cs`

Besides the claims listed under "JWT Token Structure", the token contains a hash of the account's security
stamp. ASP.NET Identity changes the stamp with the password and with the settings for two-factor login. It
is a hash because the content of a token is readable, and Identity derives codes from the stamp.

#### JWT Validation Middleware

**Location:** `Api/Program.cs`

A token is accepted if issuer, audience, signature and time are right (five minutes of tolerance), its
account exists, and the account's security stamp is still the same. So a new password ends all logins of the
account at once. A connection to the hub that is already open stays open (BAK-89).

#### Configuration

**Location:** `Api/appsettings.json`

```json
{
  "Jwt": {
    "Issuer": "your-app-name",
    "Audience": "your-app-client"
  }
}
```

**The signing key is not in the repository.** Set `Jwt:Key` from outside: the environment variable
`Jwt__Key` on a server, `dotnet user-secrets set Jwt:Key <key> --project Api/` for local development.
`scripts/dev-stack.sh` generates one. Create it with `openssl rand -base64 48`. The Api refuses to start
without a key, with one shorter than 32 bytes, and with the one that used to be committed here.

**Important:** The same `Key`, `Issuer`, and `Audience` values must be used for both token creation and validation.

---

### 2. BackerAgent - Background Service Authentication

BackerAgent runs as a background service without user interaction. It authenticates automatically using stored credentials.

#### Key Components

| Component | Purpose |
|-----------|---------|
| `AutoAuthHandler` | HTTP message handler that intercepts 401s and auto-refreshes tokens |
| `AgentLogin` | Logs in with the configured account; shared by the API client, the hub connection and the OAuth2 callback |
| `ConstantTokenProvider` | Stores the current JWT token in memory |
| `IIdentityApiService` | Client for the token endpoint |

#### Authentication Flow

```
1. BackerAgent starts
   ↓
2. Makes API request (no token yet)
   ↓
3. API returns 401 Unauthorized
   ↓
4. AutoAuthHandler intercepts 401
   ↓
5. Calls /api/authb/v1/token with stored credentials
   ↓
6. Receives JWT token
   ↓
7. Stores token in ConstantTokenProvider
   ↓
8. Retries original request WITH token
   ↓
9. API validates token → 200 OK
```

#### AutoAuthHandler

**Location:** `Tools/AutoAuthHandler.cs`

**Purpose:** Automatically handles token acquisition and refresh.

```csharp
protected override async Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request, 
    CancellationToken cancellationToken)
{
    // 1. Add existing token if available
    var token = await _staticTokenProvider.GetToken();
    if (!string.IsNullOrEmpty(token))
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    // 2. Send request
    var response = await base.SendAsync(request, cancellationToken);

    // 3. If 401, obtain new token and retry
    if (response.StatusCode == HttpStatusCode.Unauthorized)
    {
        var newToken = await _obtainTokenAsync(_serviceProvider, cancellationToken);
        if (string.IsNullOrWhiteSpace(newToken))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        
        _staticTokenProvider.SetToken(newToken);
        
        // Clone and retry with new token
        var newRequest = await CloneHttpRequestMessageAsync(request);
        newRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", newToken);
        
        return await base.SendAsync(newRequest, cancellationToken);
    }

    return response;
}
```

#### Hub Connection and OAuth2 Callback

- The agent connects to the hub at `HannibalServiceClient:BaseUrl`, and only after a successful
  login. `RCloneService:UrlSignalR` must be set, but is not used for the connection.
- The first account that logs in is used until the agent is restarted, because rclone runs with that
  account's storages. A changed password for the same account is used at the next login.
- When the server refuses the password, the agent writes one warning to its log and keeps trying.
- It logs in before it forwards an OAuth2 code, and does not forward it when that fails. The server
  refuses a code from a user other than the one who started the login.
- Agents built before this still connect and call back without a token. The server accepts that for
  now.

#### DI Registration

**Location:** `BackerAgent/DependencyInjection.cs`

```csharp
services
    .AddHttpClient<IHannibalServiceClient, HannibalServiceClient>((sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<HannibalServiceClientOptions>>().Value;
        client.BaseAddress = new Uri(options.BaseUrl);
    })
    .AddHttpMessageHandler(sp =>
    {
        return new AutoAuthHandler(
            sp,
            sp.GetRequiredService<IStaticTokenProvider>(),
            new HttpClient(),
            (serviceProvider, cancellationToken) =>
                serviceProvider.GetRequiredService<AgentLogin>().LoginAsync(cancellationToken));
    });
```

#### Configuration

**Location:** BackerAgent's `appsettings.json` or user secrets

```json
{
  "RCloneService": {
    "BackerUsername": "user@example.com",
    "BackerPassword": "password123"
  },
  "HannibalServiceClient": {
    "BaseUrl": "http://localhost:5288"
  }
}
```

---

### 3. Frontend (Poe/Blazor) - User-Initiated Authentication

The login page asks the API for a token and keeps it in a cookie. Blazor pages send it with every call.

#### Key Components

| Component | Purpose |
|-----------|---------|
| Cookie `.AspNetCore.Cookies` | Tells the website who is logged in |
| Cookie `access_token` | The API's token |
| `HttpContextTokenProvider` | Reads the token from its cookie |
| `AddTokenHandler` | Adds the token to outgoing HTTP requests |
| `FrontendHttpRedirectHandler` | Leads to the login page when the API refuses the token |

#### How long a login lasts

- 90 days with "Remember me" and 72 hours without, counted from the login. Using the website does not
  extend it. Without "Remember me" it also ends with the browser session.
- Both cookies end together with the token. Every page with `[Authorize]` then leads to the login page.
- After a new password the cookies are still there in other browsers, but the API refuses the token. The
  next page or button that needs the API leads to the login page. Only the dashboard, which asks for
  nothing, still shows the name.
- `FrontendHttpRedirectHandler` is created with the page's `NavigationManager`
  (`frontend/Poe/DependencyInjection.cs`). `AddHttpMessageHandler` would not do: the factory creates
  handlers in a scope of its own. The refused call does not return, so that no error flashes up.

#### Changing the password

On the Account page. It uses Identity's `POST /api/auth/v1/manage/info`. All logins of the account end, and
the agents get no jobs until the new password is entered in YourBacker. The server gives a job up after two
minutes without a report. Shortly before that the agent ends the transfer by itself (`JobReporting`), as it
does when the server cannot be reached: another agent may get the repetition.

#### AddTokenHandler

**Location:** `Tools/AddTokenHandler.cs`

```csharp
public class AddTokenHandler : DelegatingHandler
{
    private readonly ITokenProvider _tokenProvider;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var token = await _tokenProvider.GetToken();
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
```

---

## Token Providers

The system uses different token providers depending on context:

| Provider | Used By | Storage | Purpose |
|----------|---------|---------|---------|
| `ConstantTokenProvider` | BackerAgent | In-memory | Stores token obtained via AutoAuthHandler |
| `HttpContextTokenProvider` | Frontend | Cookie `access_token` | Reads the token of the logged-in user |

### ITokenProvider Interface

```csharp
public interface ITokenProvider
{
    Task<string?> GetToken();
}
```

### IStaticTokenProvider Interface

```csharp
public interface IStaticTokenProvider : ITokenProvider
{
    void SetToken(string token);
}
```

---

## JWT Token Structure

### Claims

| Claim | Description |
|-------|-------------|
| `sub` | User ID (GUID) |
| `email` | User's email address |
| `jti` | Unique token identifier |
| `name` | Username |
| `role` | User roles (if any) |
| `stamp` | Hash of the account's security stamp |
| `exp` | Expiration timestamp |
| `iss` | Token issuer |
| `aud` | Token audience |

### Example Decoded Token

```json
{
  "sub": "88d28f79-7ca1-4c6c-ab02-a74723e974a4",
  "email": "user@example.com",
  "jti": "ece64956-a247-45a8-adcf-04903b16748d",
  "name": "user@example.com",
  "exp": 1768838647,
  "iss": "your-app-name",
  "aud": "your-app-client"
}
```

---

## Security Considerations

### Current Limitations

1. **No Refresh Tokens**
   When the login of the website expires, the user logs in again. Logging out deletes it in the browser; a
   copy stays valid until it expires or the password is changed.

2. **Credentials in Config**
   BackerAgent stores credentials in appsettings. Consider using:
   - User secrets (development)
   - Environment variables (production)
   - Azure Key Vault or similar (cloud)

### Recommendations

1. **Secure Credential Storage**
   - Never commit credentials to source control
   - Use secrets management in production

2. **HTTPS Only**
   - Always use HTTPS in production
   - Tokens are sent in headers and can be intercepted

---

## Troubleshooting

### Common Issues

#### 1. "401 Unauthorized" After Token Obtained

**Symptom:** Token endpoint returns 200, but subsequent requests still fail with 401.

**Causes:**
- Token not added to retry request (Bug fixed in AutoAuthHandler)
- Issuer/Audience mismatch between token creation and validation
- Different JWT signing keys

**Solution:** Verify `Jwt:Issuer` and `Jwt:Audience`, and that `Jwt:Key` was not replaced after the token was issued; logging in again then helps.

#### 2. "Token validation failed"

**Symptom:** API logs show `❌ Authentication failed: ...`

**Causes:**
- Expired token, or one from before a change of the password. Normal: the agent logs in again
- Invalid signature (wrong key)
- Clock skew between servers

**Solution:** Check API logs for specific validation error.

#### 3. Infinite 401 Loop

**Symptom:** Agent keeps retrying authentication forever.

**Causes:**
- Invalid credentials
- Token endpoint returning 401
- Wrong token endpoint URL

**Solution:** 
- Verify credentials are correct
- Check token endpoint is accessible
- The agent logs in once for each refused request. Its log says so when the server refuses the password

---

## Files Reference

| File | Component | Purpose |
|------|-----------|---------|
| `Tools/TokenService.cs` | API | Creates JWT tokens |
| `Tools/AutoAuthHandler.cs` | BackerAgent | Auto-refresh on 401 |
| `Tools/ConstantTokenProvider.cs` | BackerAgent | In-memory token storage |
| `Tools/HttpContextTokenProvider.cs` | Frontend | Reads the token from its cookie |
| `frontend/Poe/DependencyInjection.cs` | Frontend | API clients, redirect to the login page |
| `Tools/AddTokenHandler.cs` | Frontend | Add token to requests |
| `Tools/ITokenProvider.cs` | Shared | Token provider interface |
| `Tools/IStaticTokenProvider.cs` | Shared | Settable token provider interface |
| `Api/Program.cs` | API | JWT validation config |
| `BackerAgent/DependencyInjection.cs` | BackerAgent | HTTP client setup |

---

## Future Enhancements

1. **OAuth2 for External Services**
   - Already partially implemented for Dropbox/OneDrive
   - Separate from user authentication

2. **API Keys for Service-to-Service**
   - Alternative to JWT for background services
   - Simpler, no expiration concerns

3. **Multi-Factor Authentication**
   - Add TOTP support for frontend login
   - Integrate with ASP.NET Identity MFA
