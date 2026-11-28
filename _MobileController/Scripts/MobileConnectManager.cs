using System;
using System.Threading.Tasks;
using Firebase.Auth;
using Firebase.Database;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public class MobileConnectManager : MonoBehaviour
{
    [Header("UI Panels & Buttons")]
    public GameObject loginPanel;
    public Button signInButton;
    public GameObject loadingPanel;

    [Header("UI Texts")]
    public TextMeshProUGUI statusText;

    [Header("Google OAuth Config")]
    public string googleWebClientId = "WEB_CLIENT_ID";

    private FirebaseAuth _auth;
    private DatabaseReference _pairingRef;
    private EventHandler<ValueChangedEventArgs> _pairingHandler;
    private bool _busy;
    private bool _confirming;

    private void Start()
    {
        _auth = FirebaseAuth.DefaultInstance;

        if (signInButton != null) signInButton.onClick.AddListener(OnClickSignIn);

        if (_auth.CurrentUser != null)
        {
            StartPairing(_auth.CurrentUser);
        }
        else
        {
            SetPanels(login: true);
            UpdateStatus("กรุณากด Sign In ด้วยบัญชี Google เดียวกับบน PC");
        }
    }

    public async void OnClickSignIn()
    {
        if (_busy) return;
        _busy = true;
        if (signInButton != null) signInButton.interactable = false;

        try
        {
            UpdateStatus("กำลังเปิดหน้าล็อกอิน Google...");
            FirebaseUser user = await SignInWithGoogleAsync();

            if (user != null) StartPairing(user);
            else UpdateStatus("การเข้าสู่ระบบถูกยกเลิก หรือหมดเวลา");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Mobile Sign-In Error] {ex}");
            UpdateStatus("เกิดข้อผิดพลาด: " + ex.Message);
        }
        finally
        {
            _busy = false;
            if (signInButton != null && loginPanel != null && loginPanel.activeSelf)
                signInButton.interactable = true;
        }
    }

    private async Task<FirebaseUser> SignInWithGoogleAsync()
    {
#if UNITY_EDITOR || UNITY_STANDALONE
        string idToken = await GoogleDesktopSignIn.GetIdTokenAsync(
            googleWebClientId, FirebaseConfig.MobileEditorPort);
        if (string.IsNullOrEmpty(idToken)) return null;

        Credential credential = GoogleAuthProvider.GetCredential(idToken, null);
        return await _auth.SignInWithCredentialAsync(credential);
#else
        var provider = new FederatedOAuthProvider();
        provider.SetProviderData(new FederatedOAuthProviderData { ProviderId = "google.com" });
        AuthResult result = await _auth.SignInWithProviderAsync(provider);
        return result?.User;
#endif
    }

    private void StartPairing(FirebaseUser user)
    {
        SetPanels(login: false);
        UpdateStatus("กำลังค้นหาและเชื่อมต่อกับจอ PC...");

        var db = FirebaseDatabase.GetInstance(FirebaseConfig.DatabaseUrl);
        _pairingRef = db.RootReference.Child("pairings").Child(user.UserId);

        RemoveListener();
        _pairingHandler = OnPairingChanged;
        _pairingRef.ValueChanged += _pairingHandler;
    }

    private async void OnPairingChanged(object sender, ValueChangedEventArgs args)
    {
        if (args.DatabaseError != null)
        {
            Debug.LogError($"[Mobile DB Error] {args.DatabaseError.Message}");
            UpdateStatus("เชื่อมต่อฐานข้อมูลไม่สำเร็จ: " + args.DatabaseError.Message);
            return;
        }

        string pcStatus = args.Snapshot.Exists && args.Snapshot.HasChild("pcStatus")
            ? args.Snapshot.Child("pcStatus").Value?.ToString()
            : null;

        if (pcStatus != "WAITING")
        {
            if (pcStatus == null)
                UpdateStatus("ยังไม่พบจอ PC ที่เปิดรอ... กรุณากด Sign In บน PC ก่อน");
            return;
        }

        if (_confirming) return;
        _confirming = true;

        try
        {
            UpdateStatus("พบจอ PC แล้ว กำลังตรวจสอบข้อมูลผู้เล่น...");

            // เช็กใน users/{userId} ว่ามี Profile อยู่แล้วหรือไม่
            var db = FirebaseDatabase.GetInstance(FirebaseConfig.DatabaseUrl);
            var userProfileSnapshot = await db.RootReference.Child("users").Child(_auth.CurrentUser.UserId).GetValueAsync();

            bool hasProfile = userProfileSnapshot.Exists && userProfileSnapshot.HasChild("displayName");

            // อัปเดตข้อมูลการจับคู่
            await _pairingRef.Child("mobileConnected").SetValueAsync(true);
            await _pairingRef.Child("hasProfile").SetValueAsync(hasProfile);

            RemoveListener();

            if (hasProfile)
            {
                UpdateStatus("พบข้อมูลเดิม เข้าสู่เมือง...");
                SceneManager.LoadScene("Mobile_Town");
            }
            else
            {
                UpdateStatus("กรุณาตั้งชื่อและระบุข้อมูลผู้เล่น...");
                SceneManager.LoadScene("Mobile_SetupProfile");
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Mobile Pairing Error] {ex}");
            UpdateStatus("ยืนยันการเชื่อมต่อไม่สำเร็จ: " + ex.Message);
            _confirming = false;
        }
    }

    private void SetPanels(bool login)
    {
        if (loginPanel != null) loginPanel.SetActive(login);
        if (loadingPanel != null) loadingPanel.SetActive(!login);
    }

    private void UpdateStatus(string msg)
    {
        if (statusText != null) statusText.text = msg;
        Debug.Log($"[Mobile Connect] {msg}");
    }

    private void RemoveListener()
    {
        if (_pairingRef != null && _pairingHandler != null)
            _pairingRef.ValueChanged -= _pairingHandler;
        _pairingHandler = null;
    }

    private void OnDestroy()
    {
        RemoveListener();
        if (signInButton != null) signInButton.onClick.RemoveListener(OnClickSignIn);
    }
}