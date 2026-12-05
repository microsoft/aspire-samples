package com.microsoft.aspire.samples.petclinic;

import java.util.List;
import java.util.Optional;

import jakarta.persistence.LockModeType;

import org.springframework.data.jpa.repository.JpaRepository;
import org.springframework.data.jpa.repository.Lock;

public interface VetRepository extends JpaRepository<Vet, Long> {
    List<Vet> findAllByOrderByLastNameAscFirstNameAsc();

    /** The vets with a specialty, with their rows locked until the transaction ends ({@code select ... for update}). */
    @Lock(LockModeType.PESSIMISTIC_WRITE)
    List<Vet> findBySpecialtyOrderByLastNameAscFirstNameAsc(String specialty);

    @Lock(LockModeType.PESSIMISTIC_WRITE)
    Optional<Vet> findLockedById(Long id);

    /** Every vet, with their rows locked until the transaction ends, in the same order as the specialty query. */
    @Lock(LockModeType.PESSIMISTIC_WRITE)
    List<Vet> findLockedByOrderByLastNameAscFirstNameAsc();
}
