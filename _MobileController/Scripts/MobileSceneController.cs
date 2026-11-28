using UnityEngine;
using UnityEngine.SceneManagement;

public class MobileSceneController : MonoBehaviour
{
    private bool _isTransitioned = false;

    private void Update()
    {
        if (_isTransitioned) return;

        // เมื่อ Host เสก MiniGameCore ขึ้นในระบบ เครือข่ายจะส่งสคริปต์นี้มายังมือถือ
        var core = FindAnyObjectByType<MiniGameCore>();
        if (core != null)
        {
            _isTransitioned = true;
            // สลับมือถือไปยังฉากจอยควบคุมทันที
            SceneManager.LoadScene("Mobile_Controller");
        }
    }
}