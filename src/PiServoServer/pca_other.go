//go:build !linux

package main

import "fmt"

// Hors Linux (dev Windows), pas d'/dev/i2c-1 : openPCA échoue proprement
// et le serveur retombe en mode stub protocole.
type pcaDevice struct{}

func openPCA() (*pcaDevice, error) {
	return nil, fmt.Errorf("PCA9685 I2C supporté sous Linux uniquement")
}

func (d *pcaDevice) writeBytes(b []byte) error { return nil }
