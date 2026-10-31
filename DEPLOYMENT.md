# Suryacast 4K - Deployment Guide

## Pre-Deployment Checklist

### Code Quality
- [x] All unit tests pass
- [ ] Integration tests complete
- [ ] Code review completed
- [ ] Performance benchmarks met
- [ ] Security audit completed

### Build Artifacts
- [ ] Android APK signed with production key
- [ ] Windows EXE tested on clean Windows installation
- [ ] Version numbers updated in all files
- [ ] Changelog updated

### Documentation
- [x] User guide complete
- [x] Setup instructions tested
- [x] Known issues documented
- [ ] Video tutorials created

---

## Version Management

### Update Version Numbers

#### Android (`android/app/build.gradle`)

```gradle
defaultConfig {
    versionCode 1      // Increment for each Play Store release
    versionName "1.0.0" // Semantic version
}
```

#### Windows (`windows/src/Suryacast.App/Suryacast.App.csproj`)

```xml
<PropertyGroup>
    <Version>1.0.0</Version>
    <AssemblyVersion>1.0.0.0</AssemblyVersion>
    <FileVersion>1.0.0.0</FileVersion>
</PropertyGroup>
```

---

## Android Deployment

### Google Play Store Deployment

#### 1. Prepare for Play Store

**Required Assets**:
- High-res icon (512x512 PNG)
- Feature graphic (1024x500 PNG)
- Screenshots (phone + tablet)
- Privacy policy URL
- App description (short + full)

**Store Listing**:
```
Title: Suryacast 4K
Short Description: Professional 4K screen mirroring for Windows gaming
Category: Tools
Content Rating: Everyone
```

#### 2. Create Signed Release Build

See `BUILDING.md` for signing instructions.

```powershell
cd android
.\gradlew.bat bundleRelease  # For Play Store (AAB)
# OR
.\gradlew.bat assembleRelease  # For APK
```

#### 3. Upload to Play Console

1. Go to [Google Play Console](https://play.google.com/console)
2. Create new application
3. Upload AAB: Production → Create new release
4. Fill in release notes
5. Submit for review

**Review Time**: Typically 1-7 days

#### 4. Staged Rollout (Recommended)

Start with small percentage:
- Day 1: 10% of users
- Day 3: 25% of users
- Day 7: 50% of users
- Day 14: 100% of users

Monitor crash reports between each stage.

### Alternative Distribution (APK Direct Download)

For early access or beta testing:

```powershell
# Build signed APK
cd android
.\gradlew.bat assembleRelease

# Host on your server
# Users download and install manually
# Requires "Install from Unknown Sources" enabled
```

**Warnings for Users**:
- Enable: Settings → Security → Unknown Sources
- Scan APK with antivirus
- Only download from official source

---

## Windows Deployment

### Self-Contained EXE Distribution

#### 1. Build Production EXE

```powershell
cd windows
dotnet publish src/Suryacast.App/Suryacast.App.csproj `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output ./dist `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishReadyToRun=true
```

#### 2. Test on Clean Windows Installation

Requirements:
- Fresh Windows 10/11 VM or PC
- No .NET installed
- Standard user account (not admin)

Test:
1. Copy `Suryacast.exe` to clean system
2. Run without admin rights
3. Verify all features work
4. Check for missing dependencies

#### 3. Create Installer (Optional)

**Option A: WiX Toolset**

Install [WiX Toolset](https://wixtoolset.org/)

Create `installer.wxs`:
```xml
<?xml version="1.0" encoding="UTF-8"?>
<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi">
  <Product Id="*" Name="Suryacast 4K" Language="1033" 
           Version="1.0.0" Manufacturer="Your Company">
    <Package InstallerVersion="200" Compressed="yes" />
    <!-- Configuration here -->
  </Product>
</Wix>
```

Build MSI:
```powershell
candle installer.wxs
light -out Suryacast-Setup.msi installer.wixobj
```

**Option B: Inno Setup**

Install [Inno Setup](https://jrsoftware.org/isinfo.php)

Create `installer.iss`:
```ini
[Setup]
AppName=Suryacast 4K
AppVersion=1.0.0
DefaultDirName={pf}\Suryacast
OutputDir=output
OutputBaseFilename=Suryacast-Setup

[Files]
Source: "dist\Suryacast.exe"; DestDir: "{app}"

[Icons]
Name: "{commondesktop}\Suryacast 4K"; Filename: "{app}\Suryacast.exe"
```

Compile to create `Suryacast-Setup.exe`

#### 4. Code Signing (Recommended for Production)

Purchase code signing certificate from:
- DigiCert
- Sectigo
- GlobalSign

Sign the EXE:
```powershell
signtool sign /f certificate.pfx /p password /t http://timestamp.digicert.com Suryacast.exe
```

**Benefits**:
- Removes Windows SmartScreen warnings
- Increases user trust
- Required for some enterprise environments

### Microsoft Store Deployment

#### 1. Prepare Package

Convert to MSIX:
```powershell
# Install MSIX Packaging Tool from Microsoft Store
# Use GUI to package the application
```

#### 2. Submit to Partner Center

1. Create [Microsoft Partner Center](https://partner.microsoft.com/) account
2. Register as Windows developer ($19 one-time fee)
3. Create app submission
4. Upload MSIX package
5. Submit for certification

**Review Time**: Typically 1-3 days

---

## Update Strategy

### Android Updates

#### Automatic Updates (Play Store)
- Users get updates automatically
- Can enable staged rollout
- Monitor crash reports

#### Manual Updates (Direct APK)
- Implement in-app update check
- Compare version codes
- Prompt user to download new APK

```kotlin
// Check for updates
val currentVersion = BuildConfig.VERSION_CODE
val latestVersion = fetchLatestVersionFromServer()
if (latestVersion > currentVersion) {
    showUpdateDialog()
}
```

### Windows Updates

#### Option 1: Manual Check
- Add "Check for Updates" menu item
- Compare versions via API
- Download new EXE
- Prompt to restart

#### Option 2: Auto-Updater Library

Use [Squirrel.Windows](https://github.com/Squirrel/Squirrel.Windows):

```csharp
using Squirrel;

await using var mgr = new UpdateManager("https://yourserver.com/updates");
var updateInfo = await mgr.CheckForUpdate();
if (updateInfo.ReleasesToApply.Any())
{
    await mgr.UpdateApp();
    // Restart application
}
```

---

## Monitoring & Analytics

### Crash Reporting

#### Android
- [Firebase Crashlytics](https://firebase.google.com/products/crashlytics)
- [Sentry](https://sentry.io/)
- Google Play Console crash reports

#### Windows
- [Sentry](https://sentry.io/)
- [Raygun](https://raygun.com/)
- Custom crash reporting to your server

### Usage Analytics

**Respect Privacy**:
- Disclose data collection
- Allow opt-out
- Don't collect PII
- GDPR/CCPA compliant

**Recommended Tools**:
- [Mixpanel](https://mixpanel.com/)
- [Amplitude](https://amplitude.com/)
- Google Analytics for Firebase

### Performance Monitoring

Track:
- Connection success rate
- Average video latency
- Frame drop percentage
- Audio sync issues
- Battery usage (Android)

---

## Rollback Plan

### Android
- Keep previous APK/AAB versions
- Can rollback in Play Console
- Notify affected users

### Windows
- Maintain previous EXE versions
- Provide direct download links
- Clear rollback instructions

---

## Support Infrastructure

### Documentation Site
- Setup guides
- Troubleshooting
- FAQ
- Video tutorials

### Support Channels
- Email support
- Community forum
- Discord/Slack
- GitHub Issues (for bugs)

### Knowledge Base
- Common issues
- Known limitations
- Compatibility matrix
- Performance tips

---

## Legal Requirements

### Privacy Policy
Required for:
- Google Play Store
- Microsoft Store
- GDPR compliance

Include:
- What data is collected
- How data is used
- Data retention policy
- User rights
- Contact information

### Terms of Service
Define:
- Acceptable use
- Disclaimers
- Limitations of liability
- Refund policy (if paid)

### Licenses
- Third-party licenses
- Open source attributions
- Patent notices

---

## Launch Checklist

### Pre-Launch (1 week before)
- [ ] All tests passing
- [ ] Signed builds ready
- [ ] Documentation complete
- [ ] Support system ready
- [ ] Analytics configured
- [ ] Crash reporting active

### Launch Day
- [ ] Submit to stores
- [ ] Update website
- [ ] Announce on social media
- [ ] Email beta testers
- [ ] Monitor crash reports
- [ ] Monitor support requests

### Post-Launch (1 week after)
- [ ] Review crash reports
- [ ] Analyze user feedback
- [ ] Plan first update
- [ ] Respond to reviews
- [ ] Update FAQ based on questions

---

## Metrics to Track

### Technical Metrics
- Crash-free rate (target: >99%)
- Average session length
- Connection success rate
- Video quality statistics
- Audio sync accuracy

### Business Metrics
- Daily/Monthly active users
- User retention rate
- Store ratings
- Support ticket volume
- Feature usage

---

## Maintenance Schedule

### Daily
- Monitor crash reports
- Check support requests
- Review error logs

### Weekly
- Analyze usage metrics
- Update FAQ/documentation
- Plan bug fixes

### Monthly
- Review roadmap
- Plan feature releases
- Security updates

---

## Emergency Procedures

### Critical Bug Found

1. **Assess Severity**
   - Does it crash the app?
   - Does it affect all users?
   - Is there a workaround?

2. **Immediate Actions**
   - Pause rollout (if staged)
   - Prepare hotfix
   - Communicate with users

3. **Deploy Fix**
   - Fast-track testing
   - Submit emergency update
   - Monitor deployment

### Security Vulnerability

1. **Verify vulnerability**
2. **Assess impact**
3. **Develop patch**
4. **Coordinate disclosure**
5. **Deploy fix**
6. **Notify users**

---

## Resources

- [Google Play Console](https://play.google.com/console)
- [Microsoft Partner Center](https://partner.microsoft.com/)
- [Android Developer Documentation](https://developer.android.com/)
- [.NET Documentation](https://docs.microsoft.com/dotnet/)
- [WiX Toolset](https://wixtoolset.org/)
- [Inno Setup](https://jrsoftware.org/isinfo.php)

---

**Next**: See `BUILDING.md` for build instructions
