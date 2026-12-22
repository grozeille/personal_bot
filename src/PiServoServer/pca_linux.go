//go:build linux

package main

import (
	"fmt"
	"os"
	"syscall"
	"unsafe"
)

// Accès I2C utilisateur via /dev/i2c-1 + ioctl I2C_RDWR (stdlib uniquement,
// même mécanisme que i2c-tools : une transaction = adresse esclave + octets).
type pcaDevice struct {
	f *os.File
}

type i2cMsg struct {
	addr   uint16
	flags  uint16
	length uint16
	buf    *byte
}

type i2cRdwrData struct {
	msgs  *i2cMsg
	nmsgs uint32
}

const ioctlI2CRdwr = 0x0707 // valeur de /usr/include/linux/i2c-dev.h sur Raspbian

func openPCA() (*pcaDevice, error) {
	f, err := os.OpenFile("/dev/i2c-1", os.O_RDWR, 0)
	if err != nil {
		return nil, err
	}
	return &pcaDevice{f: f}, nil
}

func (d *pcaDevice) writeBytes(b []byte) error {
	if len(b) == 0 {
		return nil
	}
	msg := i2cMsg{addr: pcaAddr, flags: 0, length: uint16(len(b)), buf: &b[0]}
	data := i2cRdwrData{msgs: &msg, nmsgs: 1}
	if _, _, errno := syscall.Syscall(syscall.SYS_IOCTL, d.f.Fd(), uintptr(ioctlI2CRdwr), uintptr(unsafe.Pointer(&data))); errno != 0 {
		return fmt.Errorf("I2C_RDWR: %v", errno)
	}
	return nil
}
