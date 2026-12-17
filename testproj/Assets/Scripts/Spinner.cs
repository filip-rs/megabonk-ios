using UnityEngine;

/// <summary>Visual sanity check: rotates and bobs the object it is attached to.</summary>
public class Spinner : MonoBehaviour
{
    public Vector3 degreesPerSecond = new Vector3(15f, 45f, 0f);
    public float bobAmplitude = 0.25f;

    private Vector3 _origin;

    private void Start() => _origin = transform.position;

    private void Update()
    {
        transform.Rotate(degreesPerSecond * Time.deltaTime, Space.Self);
        transform.position = _origin + Vector3.up * (Mathf.Sin(Time.time * 2f) * bobAmplitude);
    }
}
