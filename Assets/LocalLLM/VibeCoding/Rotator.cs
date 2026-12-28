using UnityEngine;

public class Rotator : MonoBehaviour {
    public float speed = 1.0f;
    public float maxSpeed = 100.0f; // 추가된 변수
    public float height = 1.0f; // 추가된 변수
    public bool isRotating = true; // 추가된 변수

    void Update() {
        transform.Rotate(0, speed * Time.deltaTime, 0);
    }
}