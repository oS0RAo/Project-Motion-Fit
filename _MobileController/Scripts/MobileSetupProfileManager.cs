using System;
using System.Collections.Generic;
using Firebase.Auth;
using Firebase.Database;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public class MobileSetupProfileManager : MonoBehaviour
{
    [Header("UI Input Fields")]
    public TMP_InputField nameInput;
    public TMP_InputField weightInput;
    public TMP_InputField heightInput;
    public TMP_InputField ageInput;

    [Header("UI Buttons & Status")]
    public Button submitButton;
    public TextMeshProUGUI statusText;

    private FirebaseAuth _auth;
    private DatabaseReference _dbRef;
    private bool _busy;

    private void Start()
    {
        _auth = FirebaseAuth.DefaultInstance;
        _dbRef = FirebaseDatabase.GetInstance(FirebaseConfig.DatabaseUrl).RootReference;

        if (submitButton != null)
        {
            submitButton.onClick.AddListener(OnClickSubmit);
        }

        if (statusText != null) statusText.text = "กรุณากรอกข้อมูลเพื่อสร้างตัวละคร";
    }

    public async void OnClickSubmit()
    {
        if (_busy) return;

        string playerName = nameInput != null ? nameInput.text.Trim() : "";
        string weightStr = weightInput != null ? weightInput.text.Trim() : "";
        string heightStr = heightInput != null ? heightInput.text.Trim() : "";
        string ageStr = ageInput != null ? ageInput.text.Trim() : "";

        // Validation เช็กข้อมูลเบื้องต้น
        if (string.IsNullOrEmpty(playerName))
        {
            UpdateStatus("กรุณาระบุชื่อผู้เล่น");
            return;
        }

        if (!float.TryParse(weightStr, out float weight) || weight <= 0)
        {
            UpdateStatus("กรุณาระบุน้ำหนักให้ถูกต้อง");
            return;
        }

        if (!float.TryParse(heightStr, out float height) || height <= 0)
        {
            UpdateStatus("กรุณาระบุส่วนสูงให้ถูกต้อง");
            return;
        }

        if (!int.TryParse(ageStr, out int age) || age <= 0)
        {
            UpdateStatus("กรุณาระบุอายุให้ถูกต้อง");
            return;
        }

        _busy = true;
        if (submitButton != null) submitButton.interactable = false;
        UpdateStatus("กำลังบันทึกข้อมูล...");

        try
        {
            string userId = _auth.CurrentUser.UserId;

            // 1. บันทึกข้อมูล Profile ลงใน users/{userId}
            var userData = new Dictionary<string, object>
            {
                { "displayName", playerName },
                { "weight", weight },
                { "height", height },
                { "age", age },
                { "updatedAt", ServerValue.Timestamp }
            };

            await _dbRef.Child("users").Child(userId).SetValueAsync(userData);

            // 2. อัปเดตสถานะใน pairings/{userId} ให้ PC รู้ว่าสร้าง Profile เสร็จแล้ว
            await _dbRef.Child("pairings").Child(userId).Child("hasProfile").SetValueAsync(true);

            UpdateStatus("บันทึกสำเร็จ! กำลังเข้าสู่เมือง...");
            SceneManager.LoadScene("Mobile_Town");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Save Profile Error] {ex}");
            UpdateStatus("เกิดข้อผิดพลาดในการบันทึก: " + ex.Message);
            _busy = false;
            if (submitButton != null) submitButton.interactable = true;
        }
    }

    private void UpdateStatus(string msg)
    {
        if (statusText != null) statusText.text = msg;
        Debug.Log($"[Profile Setup] {msg}");
    }

    private void OnDestroy()
    {
        if (submitButton != null) submitButton.onClick.RemoveListener(OnClickSubmit);
    }
}