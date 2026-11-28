using System.Collections.Generic;
using Firebase.Auth;
using Firebase.Database;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

public class MobileTownManager : MonoBehaviour, IDragHandler, IPointerDownHandler, IPointerUpHandler
{
    [Header("Virtual Joystick UI")]
    public RectTransform joystickBg;
    public RectTransform joystickHandle;

    [Header("Action Buttons UI")]
    public Button buttonA;
    public Button buttonB;

    [Header("Minimap UI")]
    public RectTransform minimapContainer;
    public RectTransform playerBlip;
    public Vector2 worldMinBounds = new Vector2(-50f, -50f);
    public Vector2 worldMaxBounds = new Vector2(50f, 50f);

    private FirebaseAuth _auth;
    private DatabaseReference _inputRef;
    private DatabaseReference _posRef;
    private DatabaseReference _actionRef;

    private Vector2 _inputVector;
    private Vector2 _lastSentInput;

    private void Start()
    {
        _auth = FirebaseAuth.DefaultInstance;
        if (_auth.CurrentUser != null)
        {
            string userId = _auth.CurrentUser.UserId;
            var db = FirebaseDatabase.GetInstance(FirebaseConfig.DatabaseUrl);
            _inputRef = db.RootReference.Child("pairings").Child(userId).Child("input");
            _posRef = db.RootReference.Child("pairings").Child(userId).Child("position");
            _actionRef = db.RootReference.Child("pairings").Child(userId).Child("action");

            _posRef.ValueChanged += OnPositionUpdated;
        }

        if (buttonA != null) buttonA.onClick.AddListener(OnClickButtonA);
        if (buttonB != null) buttonB.onClick.AddListener(OnClickButtonB);
    }

    private void Update()
    {
        if (Vector2.Distance(_inputVector, _lastSentInput) > 0.05f)
        {
            _lastSentInput = _inputVector;
            SendInputToFirebase(_inputVector);
        }
    }

    #region Action Buttons Event
    public void OnClickButtonA()
    {
        SendActionToFirebase("INTERACT");
    }

    public void OnClickButtonB()
    {
        SendActionToFirebase("CANCEL");
    }

    private void SendActionToFirebase(string actionType)
    {
        if (_actionRef == null) return;

        var data = new Dictionary<string, object>
        {
            { "type", actionType },
            { "timestamp", ServerValue.Timestamp }
        };
        _actionRef.SetValueAsync(data);
    }
    #endregion

    #region Virtual Joystick Logic
    public void OnPointerDown(PointerEventData eventData) => OnDrag(eventData);

    public void OnDrag(PointerEventData eventData)
    {
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                joystickBg, eventData.position, eventData.pressEventCamera, out Vector2 localPoint))
        {
            Vector2 radius = joystickBg.sizeDelta / 2f;
            _inputVector = new Vector2(localPoint.x / radius.x, localPoint.y / radius.y);

            if (_inputVector.magnitude > 1.0f) _inputVector = _inputVector.normalized;

            joystickHandle.anchoredPosition = new Vector2(_inputVector.x * radius.x, _inputVector.y * radius.y);
        }
    }

    public void OnPointerUp(PointerEventData eventData)
    {
        _inputVector = Vector2.zero;
        joystickHandle.anchoredPosition = Vector2.zero;
    }

    private void SendInputToFirebase(Vector2 input)
    {
        if (_inputRef == null) return;
        var data = new Dictionary<string, object>
        {
            { "x", input.x },
            { "y", input.y }
        };
        _inputRef.SetValueAsync(data);
    }
    #endregion

    #region Minimap Logic
    private void OnPositionUpdated(object sender, ValueChangedEventArgs args)
    {
        if (args.DatabaseError != null || !args.Snapshot.Exists) return;

        float posX = System.Convert.ToSingle(args.Snapshot.Child("x").Value ?? 0);
        float posZ = System.Convert.ToSingle(args.Snapshot.Child("z").Value ?? 0);

        float normalizedX = Mathf.InverseLerp(worldMinBounds.x, worldMaxBounds.x, posX);
        float normalizedY = Mathf.InverseLerp(worldMinBounds.y, worldMaxBounds.y, posZ);

        float mapWidth = minimapContainer.rect.width;
        float mapHeight = minimapContainer.rect.height;

        float uiX = (normalizedX - 0.5f) * mapWidth;
        float uiY = (normalizedY - 0.5f) * mapHeight;

        if (playerBlip != null) playerBlip.anchoredPosition = new Vector2(uiX, uiY);
    }
    #endregion

    private void OnDestroy()
    {
        if (_posRef != null) _posRef.ValueChanged -= OnPositionUpdated;
        if (buttonA != null) buttonA.onClick.RemoveListener(OnClickButtonA);
        if (buttonB != null) buttonB.onClick.RemoveListener(OnClickButtonB);
    }
}